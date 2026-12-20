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
    private delegate void DrawPositionDelegate(GameObject* obj);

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
    public float LastSubmittedY { get; private set; } = float.NaN;
    public float LastExtra { get; private set; }
    public bool LastLandingHit { get; private set; }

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
            var sdo = GameObject.Addresses.SetDrawOffset.Value;
            if (sdo == 0) { HookStatus = "找不到游戏的 SetDrawOffset（特征码没命中）：已关闭。"; return false; }

            // 国服运行时会把入口前 8 字节换成跳转桩（FF 24 25 ...），所以不能逐字节校验入口。
            // 入口本体仍会写 DrawOffset.X/Y/Z 后按 E9 跳到落地函数；找到那条 E9 并钩它的目标。
            var b = (byte*)sdo;
            var target = (nint)0;
            var e9At = -1;
            for (var i = 20; i < 80; i++)
            {
                if (b[i] != 0xE9) continue;
                var rel = *(int*)(b + i + 1);
                if (rel <= 0 || rel > 0x100000) continue;
                e9At = i;
                target = sdo + i + 5 + rel;
                break;
            }
            if (e9At < 0 || target == 0)
            {
                HookStatus = "SetDrawOffset 入口中找不到 E9 落地跳转：已关闭。";
                return false;
            }

            hook = interop.HookFromAddress<DrawPositionDelegate>(target, Detour);
            hook.Enable();
            HookStatus = $"已建立（落地函数 @ 0x{target:X}，入口 E9 +{e9At}）";
            Plugin.Log.Information($"[LWLite] 台阶平滑: 已钩住 SetDrawOffset 落地函数 @ 0x{target:X}（入口 +{e9At}）");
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

    private void Detour(GameObject* o)
    {
        DrawCalls++;
        // 和原版 Lightwarden 一致：落地函数读取 DrawOffset 字段来更新角色渲染节点。
        // 必须在调用 Original 之前把字段改好（台阶平滑 + IK 本地视觉下压），Original 才看得到新值。
        if (active && o != null && Environment.CurrentManagedThreadId == frameThread)
        {
            try { Before(o); }
            catch (Exception ex) { Fail(ex); }
            LastLandingHit = true;
        }
        hook!.Original(o);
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
        // 起跳/腾空（Grounded=false）时：台阶平滑量立刻归零，IK 下压也不叠加，
        // 否则上台阶留下的 X 或低点下沉的 Extra 会把视觉高度往下拽，看起来就是"跳不起来"。
        var grounded = Grounded(o);
        if (!grounded) s.Drop();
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
                if (smooth && (smoothOthers || o == player) && grounded)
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
        var extra = grounded ? ExtraFor(o) : 0f;
        if (extra != 0f && float.IsFinite(o->DrawOffset.Y)) o->DrawOffset.Y += extra;
        LastExtra = extra;
        LastSubmittedY = o->DrawOffset.Y;
    }

    private void Put(GameObject* o, StepState s)
    {
        var w = s.ToWrite();
        if (!w.HasValue) return;
        var extra = Grounded(o) ? ExtraFor(o) : 0f;
        o->DrawOffset.Y = w.Value + extra;
        hook!.Original(o);
        LastExtra = extra;
        LastSubmittedY = o->DrawOffset.Y;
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
                    // 释放时无论 Extra 是否已清空，都把落地函数提交回游戏基线。
                    o->DrawOffset.Y = s.Base;
                    hook.Original(o);
                    o->DrawOffset.Y = s.Base;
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
