using System;
using System.Collections.Generic;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using GameObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;
using CsCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace LightwardenLite.Character;

/// <summary>
/// 台阶平滑 —— 原版 Lightwarden 的 <c>StepSmoother</c>（plugin/Steps.cs，AGPL v3）移植。
///
/// 钩的是游戏"把 GameObject 的位置写进画面偏移"的那个函数（`SetDrawOffset` 直接跳进去的落地函数，
/// `SetPosition` 也会调它）。在它真正执行**之前**，把 <c>DrawOffset.Y</c> 换成
/// 「游戏自己的偏移 + 我们的平滑量 + 足部 IK 的下压量」。于是：
///
///   - 上下楼梯时 <c>Position.Y</c> 那一格一格的跳，被从画面上扣掉再慢慢补回 → 人走楼梯是平滑的；
///   - 足部 IK 算出的 <c>Drop</c>（身体要下沉多少才够得着脚）终于有地方可写 → 台阶上能蹲得下去。
///
/// 这两个是同一个钩子的两件事，所以必须放在一起 —— 上一版 IK 只弯腿不降身体，
/// 在台阶上必然够不着地面。
/// </summary>
internal sealed unsafe class StepSmoother : IDisposable
{
    private delegate void DrawPositionDelegate(GameObject* obj, float x, float y, float z);

    private Hook<DrawPositionDelegate>? hook;
    private bool tried;

    public string Status { get; private set; } = "未启动";
    public string HookStatus { get; private set; } = "未建立";
    public bool Failed { get; private set; }

    public int Smoothing { get; private set; }
    public long StepsTaken { get; private set; }
    public float Largest { get; private set; }
    public int Tracked => states.Count;
    public int DrawCalls { get; private set; }

    private bool active, others, smooth, smoothOthers;
    private float omega = 31.6f, maxStep = 0.7f;
    private int frameThread = -1;
    private bool iterating;
    private long frame;
    private float frameDt = 1f / 60f;
    private GameObject* player;
    private bool playerAloft;

    /// <summary>由足部 IK 提供的本地视觉下压（按对象地址查，返回 Y 偏移，米）。只影响本地显示。</summary>
    internal Func<nint, float>? ExtraDrop;

    private float ExtraFor(GameObject* o)
    {
        try
        {
            var v = ExtraDrop?.Invoke((nint)o) ?? 0f;
            return float.IsFinite(v) ? Math.Clamp(v, -1.5f, 0f) : 0f;
        }
        catch { return 0f; }
    }

    private readonly Dictionary<nint, StepState> states = new();
    private readonly List<nint> drop = new();
    private const int MaxStates = 512;
    private double clock;

    private bool EnsureHook(IGameInteropProvider interop)
    {
        if (hook != null) return true;
        if (tried) return false;
        tried = true;
        try
        {
            // 直接钩 CS 暴露的 SetDrawOffset 入口。
            // 旧实现要求入口前 35 字节逐字节等于国际服样本，再按 E9 找落地函数；
            // 国服入口指令布局不同时直接失败，导致 StepSmoother 整块 inactive，
            // IK 下压写了 DrawOffset 也会在渲染前被游戏重写掉。
            var sdo = GameObject.Addresses.SetDrawOffset.Value;
            if (sdo == 0) { HookStatus = "找不到游戏的 SetDrawOffset（特征码没命中）：已关闭。"; return false; }

            hook = interop.HookFromAddress<DrawPositionDelegate>(sdo, Detour);
            hook.Enable();
            HookStatus = $"已建立（入口直钩）@ 0x{sdo:X}";
            Plugin.Log.Information($"[LWLite] 台阶平滑: 已钩住 SetDrawOffset 入口 @ 0x{sdo:X}");
            return true;
        }
        catch (Exception ex)
        {
            try { hook?.Dispose(); } catch { }
            hook = null;
            HookStatus = "建立失败：" + ex.Message;
            Plugin.Log.Error(ex, "[LWLite] 台阶平滑: 钩子建立失败");
            return false;
        }
    }

    private void Fail(Exception ex)
    {
        if (Failed) return;
        Failed = true;
        active = false;
        Status = "出错后已停止：" + ex.GetType().Name + " " + ex.Message;
        Plugin.Log.Error(ex, "[LWLite] 台阶平滑: 运行出错，本会话关闭");
        try { Plugin.Print("[台阶平滑] 运行出错，本会话关闭：" + Status); } catch { }
    }

    private static bool IsCharacterKind(GameObject* o)
    {
        var k = o->ObjectKind;
        return k == GameObjectKind.Pc || k == GameObjectKind.BattleNpc || k == GameObjectKind.EventNpc
            || k == GameObjectKind.Companion || k == GameObjectKind.Retainer;
    }

    private bool Grounded(GameObject* o)
    {
        var c = (CsCharacter*)o;
        var m = c->Mode;
        if (!(m == CharacterModes.Normal || m == CharacterModes.EmoteLoop || m == CharacterModes.Carrying
              || m == CharacterModes.InPositionLoop || m == CharacterModes.AnimLock || m == CharacterModes.Performance)) return false;
        if (o == player && playerAloft) return false;
        return !c->IsJumping();
    }

    private void Detour(GameObject* o, float x, float y, float z)
    {
        DrawCalls++;
        if (o == null)
        {
            hook!.Original(o, x, y, z);
            return;
        }
        if (active && Environment.CurrentManagedThreadId == frameThread)
        {
            try
            {
                if (IsCharacterKind(o) && (others || o == player))
                {
                    // Original 是"提交到渲染变换"的落地函数：只改字段不传给它，画面不会动。
                    // 先把游戏传入的基线放进字段，让 Before 的基线检测读到真实值；
                    // 然后算出台阶平滑修正，再叠加 IK 本地视觉下压，最终一起传给 Original。
                    o->DrawOffset.X = x;
                    o->DrawOffset.Y = y;
                    o->DrawOffset.Z = z;
                    Before(o);
                    var finalY = o->DrawOffset.Y;
                    var extra = ExtraFor(o);
                    if (extra != 0f && float.IsFinite(finalY)) finalY += extra;
                    o->DrawOffset.Y = finalY;
                    hook!.Original(o, x, finalY, z);
                    o->DrawOffset.Y = finalY;
                    return;
                }
            }
            catch (Exception ex) { Fail(ex); }
        }
        hook!.Original(o, x, y, z);
    }

    private void Before(GameObject* o)
    {
        if (!IsCharacterKind(o)) return;
        if (!others && o != player) return;
        var y = o->Position.Y;
        var x = o->Position.X;
        var z = o->Position.Z;
        if (!float.IsFinite(y) || !float.IsFinite(x) || !float.IsFinite(z)) return;

        var key = (nint)o;
        if (!states.TryGetValue(key, out var s) || s.EntityId != o->EntityId || s.Index != o->ObjectIndex)
        {
            if (iterating) return;
            if (s != null) states.Remove(key);
            if (states.Count >= MaxStates) return;
            states[key] = new StepState(x, y, z, o->DrawOffset.Y) { EntityId = o->EntityId, Index = o->ObjectIndex };
            return;
        }

        s.TakeBase(o->DrawOffset.Y, frame);
        switch (s.Look(x, y, z, frameDt, maxStep, frame, out var dy))
        {
            case StepState.Change.Jump:
                s.Drop();
                break;
            case StepState.Change.Continuous:
                s.Drop();
                break;
            case StepState.Change.Candidate:
                if (s.GameCancels(dy, frame)) break;
                if (smooth && (smoothOthers || o == player) && Grounded(o))
                {
                    s.Step(dy, clock, frame, maxStep);
                    StepsTaken++;
                    if (MathF.Abs(dy) > Largest) Largest = MathF.Abs(dy);
                }
                break;
        }
        s.Remember(x, y, z);
        var w = s.ToWrite();
        if (w.HasValue) o->DrawOffset.Y = w.Value;
    }

    private void Put(GameObject* o, StepState s)
    {
        var w = s.ToWrite();
        if (!w.HasValue) return;
        var x = o->DrawOffset.X;
        var z = o->DrawOffset.Z;
        // Frame 在渲染前主动同步：台阶平滑量 + IK 本地视觉下压一起传给落地函数。
        var finalY = w.Value + ExtraFor(o);
        o->DrawOffset.Y = finalY;
        hook!.Original(o, x, finalY, z);
        o->DrawOffset.Y = finalY;
    }

    /// <summary>被跟随角色的状态（它的偏移里有 IK 的下压量）；没有就 null。</summary>
    public StepState? StateOf(GameObject* o)
    {
        if (o == null || !states.TryGetValue((nint)o, out var s) || s.EntityId != o->EntityId || s.Index != o->ObjectIndex) return null;
        return s;
    }

    /// <summary>
    /// 拿一个角色的状态，没有就现在建一个。
    /// 站住不动的角色游戏可能根本不调落地函数，钩子永远遇不到它 —— 所以要能主动建。
    /// </summary>
    public StepState? Ensure(GameObject* o)
    {
        if (!active || iterating || o == null || (!others && o != player)) return null;
        var s = StateOf(o);
        if (s != null) return s;
        if (states.Count >= MaxStates) return null;
        var p = o->Position;
        if (!float.IsFinite(p.X) || !float.IsFinite(p.Y) || !float.IsFinite(p.Z)) return null;
        states.Remove((nint)o);
        s = new StepState(p.X, p.Y, p.Z, o->DrawOffset.Y) { EntityId = o->EntityId, Index = o->ObjectIndex };
        states[(nint)o] = s;
        return s;
    }

    /// <summary>每帧一次，在游戏主线程上（必须早于足部 IK 的 Frame）。</summary>
    public void Frame(IGameInteropProvider interop, bool on, bool smoothOn, bool smoothOthersToo, bool othersToo,
                      float settle, float largest, float dt, bool aloft)
    {
        frame++;
        frameThread = Environment.CurrentManagedThreadId;
        if (!float.IsFinite(dt) || dt <= 0f) dt = 1f / 60f;
        dt = MathF.Min(dt, 0.25f);
        frameDt = dt;
        clock += dt;

        if (!on || Failed || !EnsureHook(interop))
        {
            if (active || states.Count > 0) ReleaseAll();
            active = false;
            Smoothing = 0;
            Status = Failed ? "出错后已停止" : "关";
            return;
        }

        try
        {
            others = othersToo;
            smooth = smoothOn;
            smoothOthers = smoothOthersToo;
            omega = 4.74f / Math.Clamp(float.IsFinite(settle) ? settle : 0.15f, 0.05f, 0.5f);
            maxStep = Math.Clamp(float.IsFinite(largest) ? largest : 0.7f, 0.2f, 1.2f);
            playerAloft = aloft;

            var mgr = GameObjectManager.Instance();
            if (mgr == null) { ReleaseAll(); return; }
            var objects = mgr->Objects.IndexSorted;
            player = objects.Length > 0 ? objects[0].Value : null;
            active = true;

            var n = 0;
            drop.Clear();
            iterating = true;
            foreach (var (key, s) in states)
            {
                var o = s.Index < objects.Length ? objects[s.Index].Value : null;
                if (o == null || (nint)o != key || o->EntityId != s.EntityId) { drop.Add(key); continue; }
                if (!others && o != player)
                {
                    if (s.Have) { s.Drop(); s.TakeBase(o->DrawOffset.Y, frame); Put(o, s); }
                    drop.Add(key);
                    continue;
                }
                s.TakeBase(o->DrawOffset.Y, frame);
                if (s.X != 0f && !(smooth && (smoothOthers || o == player))) s.Drop();
                s.Advance(o->Position.Y, clock, frame, dt, omega, maxStep);
                if (s.X != 0f || s.IkDrop != 0f || s.Have)
                {
                    Put(o, s);
                    if (s.X != 0f) n++;
                }
            }
            iterating = false;
            foreach (var k in drop) states.Remove(k);
            Smoothing = n;

            Status = Smoothing > 0
                ? $"平滑中：{Smoothing} 个角色｜累计台阶 {StepsTaken}｜最大 {Largest:0.###} m"
                : $"就绪（{Tracked} 个角色跟踪中，当前没有台阶要平滑）";
        }
        catch (Exception ex) { iterating = false; Fail(ex); ReleaseAll(); }
    }

    /// <summary>把所有偏移还回游戏自己的，并清空（关掉 / 过场 / GPose / 加载中 / 卸载）。</summary>
    public void ReleaseAll()
    {
        active = false;
        try
        {
            var mgr = GameObjectManager.Instance();
            if (mgr != null && hook != null)
            {
                var objects = mgr->Objects.IndexSorted;
                foreach (var (key, s) in states)
                {
                    if (!s.Have) continue;
                    var o = s.Index < objects.Length ? objects[s.Index].Value : null;
                    if (o == null || (nint)o != key || o->EntityId != s.EntityId) continue;
                    var extra = ExtraFor(o);
                    if (MathF.Abs(o->DrawOffset.Y - (s.Written + extra)) <= 1e-4f
                        || MathF.Abs(o->DrawOffset.Y - s.Written) <= 1e-4f)
                    {
                        o->DrawOffset.Y = s.Base;
                        hook.Original(o, o->DrawOffset.X, s.Base, o->DrawOffset.Z);
                        o->DrawOffset.Y = s.Base;
                    }
                }
            }
        }
        catch (Exception ex) { Plugin.Log.Error(ex, "[LWLite] 台阶平滑: 还原偏移失败"); }
        states.Clear();
        Smoothing = 0;
    }

    public void Dispose()
    {
        ReleaseAll();
        try { hook?.Disable(); } catch (Exception ex) { Plugin.Log.Error(ex, "[LWLite] 台阶平滑: 关闭钩子失败"); }
        try { hook?.Dispose(); } catch { }
        hook = null;
    }
}
