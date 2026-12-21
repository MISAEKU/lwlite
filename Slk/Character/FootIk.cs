using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Character;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;
using CharacterBase = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.CharacterBase;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;
using RenderSkeleton = FFXIVClientStructs.FFXIV.Client.Graphics.Render.Skeleton;
using GameObjectKind = FFXIVClientStructs.FFXIV.Client.Game.Object.ObjectKind;
using CsCharacter = FFXIVClientStructs.FFXIV.Client.Game.Character.Character;

namespace Slk.Character;

/// <summary>
/// 足部 IK —— 原版 Lightwarden 的 <c>FootIk</c>（plugin/FootIk.cs，AGPL v3）移植。
///
/// 上一版为什么"完全没生效"，三个根因全在这个文件里：
///
///   ① **骨链找错。** 人形骨架是 <c>j_asi_a → j_asi_b → j_asi_d → j_asi_e</c>
///      （髋 → 膝 → 踝 → 趾）。我上一版用 asi_a/b/c，而 asi_c 只是中间骨，
///      所以报告里"小腿长 0.047 m" —— 两骨解算拿到的是错的腿，解出来必然是垃圾。
///
///   2) Write-back. Must run inside the anim.update hook after Original() runs.
///      0.9 follows Kinesis: batch local-pose writes (AccessBoneLocalSpace) then sync the model pose;
///      the IK solve still reads Havok's synced model pose.
///
///   ③ **缺了落脚状态机。** 见 <see cref="FootPlan"/>。
///
/// 相对原版删掉的部分：屏幕空间深度查询（FeetBridge/GroundCache，要 ReShade 插件端配合）、
/// 过场动画专用通道（FootIkCut）。高精度地面烘焙（Kinesis WorldGround）已在 0.10.3 移植进
/// <see cref="WorldGround"/>：碰撞射线之外再用场景可视模型取真实踏面，楼梯才不会被当成斜坡。
/// </summary>
internal sealed unsafe partial class FootIk : IDisposable
{
    private delegate void AnimUpdateDelegate(nint a1, nint a2);
    private Hook<AnimUpdateDelegate>? hook;
    private bool tried;

    public string Status { get; private set; } = "未启动";
    public bool Failed { get; private set; }
    public bool Hooked => hook != null;
    public long HookCalls { get; private set; }

    /// <summary>
    /// 动画更新的特征码，从最严到最松。
    ///
    /// 原版只给了最严的那一条（对全局服 7.58hf1 校验过）。国服是另一个 build，
    /// 指令调度可能不同 —— 一条都命中不了就整块功能静默失效，看起来和"没实现"一样。
    /// 所以退而求其次用更短的前缀；命中之后仍然要逐字节核对非通配位，核对不过就明确报错。
    /// </summary>
    private static readonly string[] AnimSigs =
    {
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA",
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ??",
        "57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA",
        "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30",
    };

    /// <summary>
    /// **主锚点**（0.8.5 起）：`mov rdi,rdx; mov rsi,[rip+disp32]`，全 .text 只命中一处（RVA 0xD4877）。
    ///
    /// 为什么它能替代前面那些：这台机器上运行时会把函数开头整段换成经指针槽的间接跳转桩
    /// （实测 `0xD4860` 在活内存里是 `FF 24 25 20 28 00 40 90 90 90`，磁盘文件里却是
    /// `48 89 5C 24 08 48 89 74 24 10`），于是任何含"序言 / F3 0F 10 81"的特征码全部失守。
    /// 但 `0xD4877` 这句不在被替换的区间里，文件与活内存完全一致（实测两边都是
    /// `48 8B FA 48 8B 35 9F 8D 82 02 48`），而且全 .text 唯一。
    /// </summary>
    private const string SurviveAnchor = "48 8B FA 48 8B 35 ?? ?? ?? ?? 48";

    /// <summary>
    /// 函数**中段**的锚点 —— `movss xmm0,[rcx+disp32]; mov rdi,rdx; mov rsi,[rip+disp32]`。
    /// 文件形态下全 .text 唯一（RVA 0xD486F）。运行时如果入口没被替换，这条最严。
    /// </summary>
    private const string BodyAnchor = "F3 0F 10 81 ?? ?? ?? ?? 48 8B FA 48 8B 35";

    /// <summary>宽松锚点：只留到 `mov rdi,rdx`。配合反查 + 校验，作为第二道。</summary>
    private const string LooseAnchor = "F3 0F 10 81 ?? ?? ?? ?? 48 8B FA";

    /// <summary>真正的动画更新函数序言，**一个字节都不通配**（用来认身份，不作为搜索条件）。</summary>
    private const string AnimPrologue = "48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 30 F3 0F 10 81";

    /// <summary>
    /// 判断「这一坨起始于 <paramref name="start"/>、长 <paramref name="size"/> 的代码」是不是动画更新函数。
    /// 由 <see cref="Slk.Game.SigScan.TryByAnchor"/> 在反查之后回调。
    ///
    /// 注意这里**不能用带 ?? 的宽序言**：0x40190 那个无关函数的序言是
    /// `48 89 5C 24 08 48 89 74 24 18 57 48 83 EC 30` —— 只有第 7 个字节不同，
    /// 用 `74 24 ??` 一宽就把两件事混成一件事，等于把 0.8.3 的坑又埋回去。
    /// </summary>
    private static bool AcceptAnimFunction(nint start, int size)
    {
        // 原版这个函数只有 0x6D 长；给它一个宽一点的窗，但不接受"一整个大函数"。
        if (size < 0x40 || size > 0x300) return false;

        // ① 中段那句「mov rdi,rdx; mov rsi,[rip+..]」—— 全 .text 唯一，入口被替换成跳转桩后它还在。
        if (Slk.Game.SigScan.Contains(start, size, SurviveAnchor)) return true;

        // ② 更严的版本（连前面那句 movss 一起）—— 入口没被替换时成立。
        if (Slk.Game.SigScan.Contains(start, size, BodyAnchor)) return true;

        // ③ 序言原封不动也认 —— 但必须是逐字节相符的完整序言，一个 ?? 都不能有。
        return Slk.Game.SigScan.StartsWith(start, AnimPrologue);
    }

    /// <summary>
    /// 诊断输出（<c>/slk sig</c>）：把四条特征码的命中、几个关键 RVA 的字节、
    /// 以及"那儿是不是被留下了跳转"一次打全。
    /// </summary>
    public static string SigReport()
    {
        var sb = new System.Text.StringBuilder();
        sb.Append(Slk.Game.SigScan.Describe(
            new[] { SurviveAnchor, BodyAnchor, LooseAnchor }, 0xD4860, 0xD4877, 0xD486A, 0x40190));
        sb.Append('\n');
        if (Slk.Game.SigScan.FunctionOf(0xD4860, out var f, out var sz))
            sb.Append($"  0xD4860（长 0x{sz:X}）能当动画更新函数用吗：")
              .Append(AcceptAnimFunction(f, sz) ? "能（校验通过）" : "不能（校验不过）");
        else sb.Append("  0xD4860 不在 .pdata 里");
        return sb.ToString().TrimEnd();
    }

    /// <summary>命中的是第几条特征码（诊断用）。</summary>
    public int SigIndex { get; private set; } = -1;

    /// <summary>手动指定钩子 RVA（0 = 自动定位）。由 <see cref="Retry"/> 设置。</summary>
    public long ForceRva { get; private set; }

    /// <summary>
    /// 换一个地址重装钩子（<c>/slk addr &lt;RVA&gt;</c>）。先拆旧的，再从头走一遍定位。
    /// 手动指定时不做特征校验，只按 .pdata 查该 RVA 所属函数的起点 —— 这是"自动定位挑错层次"时的逃生门。
    /// </summary>
    public string Retry(long rva)
    {
        try { hook?.Dispose(); } catch { }
        hook = null;
        tried = false;
        Failed = false;
        SigIndex = -1;
        ForceRva = rva;
        return EnsureHook() ? "钩子已重装：" + Status : "重装失败：" + Status;
    }

    /// <summary>把 "48 89 ?? .." 拆成字节数组和通配掩码。</summary>
    private static (byte[] Bytes, bool[] Known) ParsePattern(string pattern)
    {
        var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var bytes = new byte[parts.Length];
        var known = new bool[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] == "??" || parts[i] == "?") { known[i] = false; continue; }
            bytes[i] = Convert.ToByte(parts[i], 16);
            known[i] = true;
        }
        return (bytes, known);
    }

    // ── 开发版实时调参（默认 = 0.9.0.0 写死常量；Configure() 每帧从配置写入） ──
    internal float StandSpeed = 0.3f, WalkSpeed = 1.0f;
    internal float RayAbove = 0.9f, RayLength = 1.6f;
    /// <summary>脚（脚跟/脚尖）射线的长度：根平面射线只到脚下 0.7 m；悬空的脚要探到围栏/高台下方的平台，
    /// 所以脚射线单独放长（自 pos.Y+0.9 往下 3.2 m → 够到 pos.Y 以下 2.3 m）。</summary>
    internal float FootRayLength = 3.2f;
    internal int MaxOthers = 10;
    internal float OthersRange = 20f;
    internal float StandingHip = 0.78f, StandingAnkle = 0.12f;

    internal float AnkleSpring = 0.069f;
    internal float ResidualThigh = 8.6f, ResidualKnee = 10.5f, ResidualFoot = 7.5f;
    internal float SkirtSecond = 0.5f;
    internal float MaxLiftFactor = 0.65f, MaxDropFactor = 0.4f;
    internal float MinShift = 0.002f, MinPitch = 0.002f, MinSide = 0.003f;
    internal float RayRecheckDh = 0.015f, RayRecheckDy = 0.01f;
    internal int RayMaxAge = 30;
    internal float OutlierThreshold = 0.25f;
    internal int OutlierMaxFrames = 8;
    internal float AirUp = 0.025f, AirDown = 0.015f;
    /// <summary>根射线读数低于身体多少米才算「脚离地」（区分上坡的 Y 上升与真起跳）。</summary>
    private const float AirGap = 0.06f;

    // 精确网格调参
    private float MeshHalf = 1.5f;
    private int MeshMaxTris = 9000;
    private float FootHalfWidth = 0.045f;
    private float FootEnterShare = 0.40f, FootReleaseShare = 0.20f;
    private int ProbeIntervalFrames = 8;
    private float PlaneClamp = 0.25f;
    private float SlopeJoinFactor = 1.15f, FlatJoinFactor = 0.10f;
    private int ExactHoldFrames = 6;
    private float ExactHoldMatch = 0.12f;
    private int MeshMoveFrames = 4, MeshIdleFrames = 30, MeshFailCooldown = 15;
    private float MeshMoveDist = 0.30f, MeshHeightDist = 0.20f, MeshTinyMove = 0.03f, MeshTinyHeight = 0.03f;

    private FootPlan.Tuning planTuning = FootPlan.Tuning.Default;

    /// <summary>每帧把开发版调参写进 IK 各模块（Plugin.OnTick 调用）。</summary>
    internal void Configure(DevTuning d)
    {
        StandSpeed = Math.Clamp(d.StandSpeed, 0f, 5f);
        WalkSpeed = MathF.Max(StandSpeed + 0.05f, Math.Clamp(d.WalkSpeed, 0.05f, 10f));
        RayAbove = Math.Clamp(d.RayAbove, 0.1f, 5f);
        RayLength = Math.Clamp(d.RayLength, 0.2f, 8f);
        FootRayLength = Math.Clamp(d.FootRayLength, 0.3f, 10f);
        MaxOthers = Math.Clamp((int)MathF.Round(d.MaxOthers), 0, 64);
        OthersRange = Math.Clamp(d.OthersRange, 1f, 80f);
        StandingHip = Math.Clamp(d.StandingHip, 0.2f, 0.999f);
        StandingAnkle = Math.Clamp(d.StandingAnkle, 0.005f, 0.5f);

        AnkleSpring = Math.Clamp(d.AnkleSpring, 0.005f, 1f);
        ResidualThigh = Math.Clamp(d.ResidualThigh, 0.1f, 60f);
        ResidualKnee = Math.Clamp(d.ResidualKnee, 0.1f, 60f);
        ResidualFoot = Math.Clamp(d.ResidualFoot, 0.1f, 60f);
        SkirtSecond = Math.Clamp(d.SkirtSecond, 0f, 1f);
        MaxLiftFactor = Math.Clamp(d.MaxLiftFactor, 0f, 2f);
        MaxDropFactor = Math.Clamp(d.MaxDropFactor, 0f, 2f);
        MinShift = Math.Clamp(d.MinShift, 0f, 0.1f);
        MinPitch = Math.Clamp(d.MinPitch, 0f, 0.1f);
        MinSide = Math.Clamp(d.MinSide, 0f, 0.1f);
        RayRecheckDh = Math.Clamp(d.RayRecheckDh, 0.0005f, 0.5f);
        RayRecheckDy = Math.Clamp(d.RayRecheckDy, 0.0005f, 0.5f);
        RayMaxAge = Math.Clamp((int)MathF.Round(d.RayMaxAge), 1, 600);
        OutlierThreshold = Math.Clamp(d.OutlierThreshold, 0.01f, 2f);
        OutlierMaxFrames = Math.Clamp((int)MathF.Round(d.OutlierMaxFrames), 0, 120);
        AirUp = Math.Clamp(d.AirUp, 0.001f, 0.5f);
        AirDown = Math.Clamp(d.AirDown, 0.001f, 0.5f);

        MeshHalf = Math.Clamp(d.MeshHalf, 0.5f, 4f);
        MeshMaxTris = Math.Clamp((int)MathF.Round(d.MeshMaxTris), 200, 40000);
        FootHalfWidth = Math.Clamp(d.FootHalfWidth, 0.005f, 0.2f);
        FootEnterShare = Math.Clamp(d.FootEnterShare, 0.05f, 0.95f);
        FootReleaseShare = Math.Clamp(d.FootReleaseShare, 0.02f, FootEnterShare);
        ProbeIntervalFrames = Math.Clamp((int)MathF.Round(d.ProbeIntervalFrames), 1, 600);
        PlaneClamp = Math.Clamp(d.PlaneClamp, 0.02f, 1f);
        SlopeJoinFactor = Math.Clamp(d.SlopeJoinFactor, 0f, 5f);
        FlatJoinFactor = Math.Clamp(d.FlatJoinFactor, 0f, 2f);
        ExactHoldFrames = Math.Clamp((int)MathF.Round(d.ExactHoldFrames), 1, 120);
        ExactHoldMatch = Math.Clamp(d.ExactHoldMatch, 0.01f, 1f);
        MeshMoveFrames = Math.Clamp((int)MathF.Round(d.MeshMoveFrames), 1, 120);
        MeshIdleFrames = Math.Clamp((int)MathF.Round(d.MeshIdleFrames), 1, 600);
        MeshFailCooldown = Math.Clamp((int)MathF.Round(d.MeshFailCooldown), 0, 600);
        MeshMoveDist = Math.Clamp(d.MeshMoveDist, 0.01f, 3f);
        MeshHeightDist = Math.Clamp(d.MeshHeightDist, 0.01f, 3f);
        MeshTinyMove = Math.Clamp(d.MeshTinyMove, 0.001f, 1f);
        MeshTinyHeight = Math.Clamp(d.MeshTinyHeight, 0.001f, 1f);

        LegIk.SoftFrom = Math.Clamp(d.LegSoftFrom, 0.85f, 0.9999f);
        LegIk.MaxReachRatio = Math.Clamp(d.LegMaxReach, 0.85f, 0.99999f);
        LegIk.MinReachMargin = Math.Clamp(d.LegMinReachMargin, 0f, 0.05f);
        LegIk.KneeForward = Math.Clamp(d.LegKneeForward, 0f, 0.6f);

        var t = FootPlan.Tuning.Default;
        t.WeightTime = Math.Clamp(d.WeightTime, 0.005f, 2f);
        t.PlantTime = Math.Clamp(d.PlantTime, 0.005f, 2f);
        t.PlantTimeMoving = Math.Clamp(d.PlantTimeMoving, 0.005f, 2f);
        t.LevelSettle = Math.Clamp(d.LevelSettle, 0.005f, 2f);
        t.LevelSettleMoving = Math.Clamp(d.LevelSettleMoving, 0.005f, 2f);
        t.LevelJump = Math.Clamp(d.LevelJump, 0.001f, 0.5f);
        t.PitchSettle = Math.Clamp(d.PitchSettle, 0.005f, 2f);
        t.PitchSettleMoving = Math.Clamp(d.PitchSettleMoving, 0.005f, 2f);
        t.DropSettle = Math.Clamp(d.DropSettle, 0.005f, 2f);
        t.StanceSlow = Math.Clamp(d.StanceSlow, 0f, 5f);
        t.StanceFast = MathF.Max(t.StanceSlow + 0.02f, Math.Clamp(d.StanceFast, 0.05f, 10f));
        t.SpeedFastLo = Math.Clamp(d.SpeedFastLo, 0.01f, 5f);
        t.SpeedFastHi = MathF.Max(t.SpeedFastLo + 0.02f, Math.Clamp(d.SpeedFastHi, 0.05f, 12f));
        t.MaxPitchDeg = Math.Clamp(d.MaxPitchDeg, 1f, 80f);
        t.MaxPitchExactDeg = Math.Clamp(d.MaxPitchExactDeg, 1f, 80f);
        t.MaxRollDeg = Math.Clamp(d.MaxRollDeg, 0f, 80f);
        t.SideMax = Math.Clamp(d.SideMax, 0f, 2f);
        t.SeenUnderMax = Math.Clamp(d.SeenUnderMax, 0f, 2f);
        t.WalkDropShare = Math.Clamp(d.WalkDropShare, 0f, 1f);
        t.StandGate = Math.Clamp(d.StandGate, 0f, 0.5f);
        t.DropClampFactor = Math.Clamp(d.DropClampFactor, 0.1f, 5f);
        t.FoldFloor = Math.Clamp(d.FoldFloor, 0f, 0.5f);
        t.UpGateLo = Math.Clamp(d.UpGateLo, 0f, 0.9f);
        t.UpGateHi = MathF.Max(t.UpGateLo + 0.005f, Math.Clamp(d.UpGateHi, 0.01f, 1.2f));
        t.WalkUpLo = Math.Clamp(d.WalkUpLo, 0f, 1.2f);
        t.WalkUpHi = MathF.Max(t.WalkUpLo + 0.005f, Math.Clamp(d.WalkUpHi, 0.01f, 1.5f));
        planTuning = t;

        // ── Kinesis 精确踩台阶层（StairFoot / StepState / 步态时钟） ──
        StairTune.MaxStep = Math.Clamp(d.StairMaxStep, 0.2f, 1.5f);
        StairTune.Settle = Math.Clamp(d.StairSettle, 0.05f, 1f);
        StairTune.ScanInterval = Math.Clamp(d.StairScanInterval, 0.02f, 0.5f);
        StairTune.PinPad = Math.Clamp(d.StairPinPad, 0.002f, 0.08f);
        StairTune.SwingPad = Math.Clamp(d.StairSwingPad, 0f, StairTune.PinPad);
        StairTune.LiftPad = MathF.Max(StairTune.PinPad + 0.004f, Math.Clamp(d.StairLiftPad, 0.01f, 0.2f));
        StairTune.GroundLo = Math.Clamp(d.StairGroundLo, 0.002f, 0.2f);
        StairTune.GroundHi = MathF.Max(StairTune.GroundLo + 0.005f, Math.Clamp(d.StairGroundHi, 0.01f, 0.4f));
        StairTune.AnchorLimit = Math.Clamp(d.StairAnchorLimit, 0f, 0.2f);
        StairTune.PelvisTime = Math.Clamp(d.StairPelvisTime, 0.03f, 1f);
        StairTune.PelvisClear = Math.Clamp(d.StairPelvisClear, 0f, 0.15f);
        StairTune.WalkPeriod = Math.Clamp(d.StairWalkPeriod, 0.4f, 2f);
        StairTune.RunPeriod = Math.Clamp(d.StairRunPeriod, 0.25f, 1.5f);
        StairModels = d.StairModels;
    }

    private volatile bool active;
    private bool others;
    private bool walking;
    private bool emotesOn;
    private float skirtFollow = 0.7f;
    private long frame;
    private float frameDt = 1f / 60f;
    private int frameThread = -1;
    private long solvedFrame = -1;
    private int callsThisFrame;
    private long hookCalls;
    private GameObject* player;
    private bool playerAloft;

    public int Characters { get; private set; }
    public int Adjusting { get; private set; }
    public float LargestLift { get; private set; }
    public float LargestDrop { get; private set; }
    public int RaysLastFrame { get; private set; }
    public int CallsPerFrame { get; private set; }
    public long Solved { get; private set; }
    public int WalkingNow { get; private set; }
    public bool OffThread { get; private set; }
    public int KeptOf { get; private set; }
    public int KeptOk { get; private set; }

    // ── 漏斗计数：从"每帧被调用"一路数到"真的写了骨头" ────────────────────
    // 用户反复说"不生效"，而这条链上有七道闸门。任何一道关着，结果都一样是"没反应"。
    // 所以每一道都数。一条 /slk 就能看出卡在哪。
    public long FrameCalls { get; private set; }        // ① Frame 被调用
    public long PoseOk { get; private set; }            // ② 拿到人形骨架 + 骨映射
    public long EligibleSeen { get; private set; }      // ③ 判定为可接管（含入队判定）
    public long SolveCalls { get; private set; }        // ④ 每帧解算都被调了
    public long PlanActive { get; private set; }        // ⑤ 落脚计划权重 W > 0
    public long ShiftSignificant { get; private set; }  // ⑥ 算出了超过阈值的修正量
    public long WroteBones { get; private set; }        // ⑦ 真的写了骨骼

    /// <summary>诊断用放大倍数：把修正量乘上去，好让人在楼梯上一眼看见到底动没动。</summary>
    internal float DebugBoost = 1f;

    /// <summary>
    /// 诊断用：给**左脚**的地面高度加一个假的偏移（米）。
    ///
    /// 这是比 <see cref="ForceTestAt"/> 更有说服力的测试 —— 它不绕任何一条路径，
    /// 只是把"左脚底下的地面"抬高 12 cm，然后让 <see cref="FootPlan"/>、
    /// <see cref="LegIk"/>、写回全都照常跑。如果左脚抬起来了，就说明整条链是通的，
    /// 平地上"没反应"只是因为**平地上确实没有要修的东西**。
    /// </summary>
    internal float DebugLift;

    // 上一帧的实际数值，给 /slk 看"到底为什么不动"
    public float LastGRoot { get; private set; } = float.NaN;
    public float LastGHeelL { get; private set; } = float.NaN;
    public float LastGHeelR { get; private set; } = float.NaN;
    public float LastGToeL { get; private set; } = float.NaN;
    public float LastGToeR { get; private set; } = float.NaN;
    public float LastShiftL { get; private set; }
    public float LastShiftR { get; private set; }
    public float LastDrop { get; private set; }
    public float LastDropTarget { get; private set; }
    public string LastDropSpec { get; private set; } = "未运行";
    public float LastDrawOffset { get; private set; } = float.NaN;
    public bool LastVisualHave { get; private set; }
    public float LastW { get; private set; }
    public float LastUpL { get; private set; } = float.NaN;
    public float LastPosY { get; private set; } = float.NaN;
    public string LastMode { get; private set; } = "无";
    public bool LastJumping { get; private set; }
    public bool LastAirborne { get; private set; }
    public bool LastProbe { get; private set; }
    public bool LastEligible { get; private set; }
    public bool LastHaveRays { get; private set; }
    public bool LastRootFallback { get; private set; }
    public int LastSupportPinned { get; private set; } = -1;
    public float LastEffectiveRoot { get; private set; } = float.NaN;
    public string LastRayInfo { get; private set; } = "尚无玩家射线诊断";
    public long LastPlayerFrame { get; private set; } = -1;
    public bool LastMeshValid { get; private set; }
    public int LastMeshTris { get; private set; }
    public long LastMeshSeq { get; private set; }
    public float LastMeshMs { get; private set; }
    public int LastMeshAge { get; private set; }
    public bool LastExactUsed { get; private set; }
    public bool LastExactFootL { get; private set; }
    public bool LastExactFootR { get; private set; }
    public int LastExactHitsL { get; private set; }
    public int LastExactHitsR { get; private set; }
    public float LastStair { get; private set; }
    public float LastFlight { get; private set; }
    public float LastGrade { get; private set; }
    public float LastPelvis { get; private set; }
    public bool LastPinnedL { get; private set; }
    public bool LastPinnedR { get; private set; }
    public float LastPadL { get; private set; } = float.NaN;
    public float LastPadR { get; private set; } = float.NaN;
    public float LastGrounded { get; private set; } = 1f;
    public int LastStepPlants { get; private set; }
    public int LastStepPredictions { get; private set; }
    /// <summary>Solve 里最终喂给 FootPlan / StairFoot 的脚底高度（模型踏面替换后）：左/右 脚跟、脚趾。</summary>
    public float LastTreadHeelL { get; private set; } = float.NaN;
    public float LastTreadToeL { get; private set; } = float.NaN;
    public float LastTreadHeelR { get; private set; } = float.NaN;
    public float LastTreadToeR { get; private set; } = float.NaN;
    /// <summary>融合读数每端的来源位：bit0 左跟、bit1 左趾、bit2 右跟、bit3 右趾；1 = 模型踏面，0 = 旧碰撞层。</summary>
    public int LastSrcBits { get; private set; }
    /// <summary>腿够不着目标踝（LegIk 被夹到最大可达距离）与差多少（米）。</summary>
    public bool LastReachClampL { get; private set; }
    public bool LastReachClampR { get; private set; }
    public float LastReachGapL { get; private set; }
    public float LastReachGapR { get; private set; }

    private int forceLeft;
    private string? forceNote;

    internal float RollStrength;
    internal bool SoftKnee;
    internal float Response = 1f;
    internal bool RayFilter;
    internal bool RootSeen;
    /// <summary>实验：低点判定（脚底地面低于根平面时也落脚、并把身体压低跟着沉）。</summary>
    internal bool LowGround;
    /// <summary>Kinesis 精确踩台阶层（StepState 路径平滑 + StairFoot 逐脚钉踏面/预测下一级）。</summary>
    internal bool StairsOn = true;
    /// <summary>
    /// Kinesis <c>TerrainOptions.Models</c>：用场景可视模型（WorldGround）替换碰撞读数。
    /// 游戏的楼梯碰撞是一条平滑斜坡，真正的踏面/立面只存在于 BgPart 模型网格里；关掉就退回「踩假斜坡」。
    /// </summary>
    internal bool StairModels = true;
    /// <summary>玩家所在地图（WorldGround 换图时清缓存用）。</summary>
    internal ushort Territory;
    private WorldGround? world;
    private IDataManager? worldData;
    private readonly List<Vector3> worldPoints = new();
    private int worldUses;
    /// <summary>模型地面状态（诊断）：Off / Reading / Ready…</summary>
    public string LastWorldStatus { get; private set; } = "未挂接";
    public int LastWorldPieces { get; private set; }
    public int LastWorldParts { get; private set; }
    public int LastWorldWaiting { get; private set; }
    /// <summary>本帧探针里被模型高度替换掉的碰撞读数次数（&gt;0 说明真在用可视踏面）。</summary>
    public int LastWorldUses { get; private set; }
    /// <summary>实验：悬空脚（深低点）被吸到下方地面的时间常数（秒）。</summary>
    internal float LowReachTime = 0.25f;

    /// <summary>
    /// 精确地面：直接读取游戏 BGCollision 场景里角色周围的地面三角形（参考 RagdollSystem 的
    /// WorldCollisionMesh），用脚底 4×3 足迹采样 + 平面拟合求每只脚的支撑面，替代单点竖直射线。
    /// 关闭或收集失败时自动回退到原射线逻辑。
    /// </summary>
    internal bool ExactMesh = true;

    /// <summary>被"去离群"拦下的地面读数次数（诊断用：这个数很大说明射线在台阶边缘反复擦边）。</summary>
    public long Outliers { get; private set; }

    private readonly object gate = new();
    private readonly Dictionary<nint, Chara> chars = new();
    private readonly Dictionary<nint, (int Count, BoneMap? Map)> maps = new();
    private readonly List<(nint Key, float D2)> pick = new();
    private readonly HashSet<nint> want = new();
    private readonly List<nint> gone = new();
    private float largestLift, largestDrop;
    private int adjusting;
    private int walkingNow;
    private IGameInteropProvider? interop;
    private ISigScanner? scanner;
    private nint hookedAt;
    private nint forceTargetAddr;
    private bool forceReportPending;
    private Vector3? forceBaseA;

    // ── 精确碰撞网格缓存（仅本地玩家） ────────────────────────────────────────
    // MeshHalf / MeshMaxTris 已移到上方「开发版实时调参」字段。
    private readonly List<Vector3> groundVerts = new();
    private GroundTri[] groundTris = Array.Empty<GroundTri>();
    private int groundTriCount;
    private bool groundMeshValid;
    private Vector3 groundMeshCenter;
    private long groundMeshRefreshFrame = -100;
    private long groundMeshFailedFrame = -100;
    private double groundMeshMs;
    private long groundMeshSeq;

    // 脚底足迹：沿踝→趾方向 4 站 × 横向 3 点 = 每脚 12 采样（等权，每点 = 1/12 ≈ 8.3% 接地面积）
    private const int FootSamples = 12;
    private static readonly float[] SampleT = { -0.25f, 0.20f, 0.65f, 1.05f };
    private static readonly float[] SampleL = { -1f, 0f, 1f };
    // 平台切换按"接地面积百分比"（FootHalfWidth / FootEnterShare / FootReleaseShare 已移到上方调参字段）：
    //   进入另一平台：该平台至少占 40%（5/12 = 41.7%，4/12 = 33.3% 不够）；
    //   放弃当前平台：当前平台少于 20%（2/12 = 16.7% 放弃，3/12 = 25% 仍保留）。
    // 无位移也会触发的自检间隔（帧）：原地转身 / 站着不动时也周期性重扫碰撞网格、强制重打射线，不靠 Position 位移驱动。
    // ProbeIntervalFrames 已移到上方调参字段。
    // 根平面采样点：中心 + 半径 10 cm 的 8 点 + 半径 20~21 cm 的 8 点。
    // 站到高台边缘/两平台交界时，正下方可能已经是低平台，扩大一圈仍能找到逻辑高度附近的高台真实表面。
    private static readonly float[] RootOffX = { 0f, 0.10f, -0.10f, 0f, 0f, 0.08f, 0.08f, -0.08f, -0.08f, 0.21f, -0.21f, 0f, 0f, 0.15f, 0.15f, -0.15f, -0.15f };
    private static readonly float[] RootOffZ = { 0f, 0f, 0f, 0.10f, -0.10f, 0.08f, -0.08f, 0.08f, -0.08f, 0f, 0f, 0.21f, -0.21f, 0.15f, -0.15f, 0.15f, -0.15f };

    private sealed class BoneMap
    {
        public int Count;
        public readonly int[] Thigh = new int[2], Knee = new int[2], Foot = new int[2], Toe = new int[2];
        public readonly int[] SkirtF = { -1, -1 }, SkirtS = { -1, -1 };
        public int Waist = -1;
        public int[] Parents = Array.Empty<int>();
        public float StandAnkle;
        public float LegLength;
        public float StandToe = float.NaN;
        public Vector3 Forward = Vector3.UnitZ;
    }

    private sealed class Chara
    {
        public uint EntityId;
        public ushort Index;
        public readonly FootPlan Plan = new();
        public bool Eligible;
        public float SpeedWeight, Speed;
        public Vector3 LastPos;
        public bool HavePos;
        public readonly Vector3[] RayAt = new Vector3[5];
        public readonly float[] Ground = { float.NaN, float.NaN, float.NaN, float.NaN, float.NaN };
        /// <summary>原始射线读数（不受精确网格覆盖，供诊断/预览对照）。</summary>
        public readonly float[] RayGround = { float.NaN, float.NaN, float.NaN, float.NaN, float.NaN };
        public readonly Vector3[] RayNormal = { Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY };
        public bool ExactUsed;
        public readonly bool[] ExactFootOk = new bool[2];
        public readonly int[] ExactHits = new int[2];
        public readonly int[] ExactCount = new int[2];
        public readonly Vector3[] ExactSamples = new Vector3[24];
        public readonly bool[] ExactSampleValid = new bool[24];
        public readonly bool[] ExactSamplePicked = new bool[24];
        public readonly Vector3[] ExactHeel = new Vector3[2];
        public readonly Vector3[] ExactToe = new Vector3[2];
        public readonly float[] ExactHoldY = { float.NaN, float.NaN };
        public readonly long[] ExactHoldFrame = { -100, -100 };
        public readonly float[] ExactShare = { 0f, 0f };
        public int SupportPinHeld = -1;
        // 跳跃/腾空状态：向上连续抬升或游戏标记 Jumping/InFlight 时立刻置位，落地且高度回稳后才复位。
        public bool Airborne;
        public int UpFrames;
        public int AirDownFrames;
        // 原地转身活动量：Position 不位移，但朝向在变时也算"运动中"，否则脚步动画抬起时 IK 会被原版 Up 门清零。
        public Vector3 LastFwd = Vector3.UnitZ;
        public bool HaveFwd;
        public float TurnSpeed, Turning;

        /// <summary>根底下"真正的地面"的第二意见（两只脚打到的地面里最低的那个）；原版这里是屏幕深度。</summary>
        public float GroundSeen = float.NaN;
        public readonly Vector3[] Normal = { Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY };
        public readonly int[] RayAge = new int[5];
        public readonly int[] RayTryAge = new int[5];
        public readonly int[] RayMisses = new int[5];
        public readonly bool[] RayHitLast = new bool[5];
        public readonly bool[] RayDone = new bool[5];
        public readonly int[] RayRejects = new int[5];
        public float SpanL, SpanR;
        public bool HaveRays;
        public float RootGround = float.NaN;
        public bool RootFallback;
        public int SupportPinned = -1;
        public readonly Vector3[] PreviewRayStart = new Vector3[5];
        public readonly Vector3[] PreviewRayEnd = new Vector3[5];
        public readonly bool[] PreviewRayValid = new bool[5];
        public readonly bool[] PreviewRayCached = new bool[5];
        public bool HavePreview;
        public float VisualDrop;
        // Kinesis-style pose-layer state: ankle correction spring, residual easing, per-frame local edits.
        public readonly float[] Corr = new float[2], CorrV = new float[2];
        public readonly int[] BasisBone = { -1, -1, -1, -1, -1, -1, -1, -1, -1, -1 };
        public readonly Quaternion[] BasisRot = new Quaternion[10];
        public readonly Quaternion[] Residual = new Quaternion[10];
        public bool Easing;
        public readonly int[] EditBone = new int[12];
        public readonly Quaternion[] EditRot = new Quaternion[12];
        public readonly bool[] EditMove = new bool[12];
        public readonly Vector3[] EditTrans = new Vector3[12];
        public int EditCount;
        public Vector2 Vel;
        public Vector2 Grad;
        public float Moving;
        public readonly Vector3[] PrevAt = new Vector3[5];
        public bool HavePrevAt;
        public readonly Vector3[] FootW = new Vector3[2];
        public readonly float[] FootSpeed = { float.NaN, float.NaN };
        // 双源融合后的脚底高度（已做站定防抖）与是否已建立基准。
        public readonly float[] FusedHeel = { float.NaN, float.NaN };
        public readonly float[] FusedToe = { float.NaN, float.NaN };
        public readonly bool[] HaveFused = new bool[2];
        // 站定中值滤波滑窗（每只脚 跟/趾 各 5 帧）：吃掉 1~2 帧尖峰（模型块重建 / 换簇 / 射线擦边）。
        public const int FuseWindow = 5;
        public readonly float[] RawHeel = new float[FuseWindow * 2];
        public readonly float[] RawToe = new float[FuseWindow * 2];
        public readonly int[] RawAt = new int[2];
        public readonly int[] RawCount = new int[2];
        // 上一帧哪些端点用了模型踏面（bit0 左跟 bit1 左趾 bit2 右跟 bit3 右趾）—— 用于模型粘滞与短暂不可用保持。
        public int ModelBits;
        public readonly float[] ModelHold = new float[2];
        public readonly float[] ModelHoldY = { float.NaN, float.NaN };
        public readonly float[] ModelHoldG = { float.NaN, float.NaN };
        public readonly Vector2[] ModelHoldXZ = new Vector2[2];
        // grounded 低通状态（防阈值附近抖动让膝盖一抽一抽）。
        public float GroundedS = 1f;
        public bool HaveGrounded;
        public long FootWFrame = -10;
        public bool Wrote;
        public nint WrotePose;
        public int WroteBone;
        public Quaternion WroteRot;
        public long WroteFrame;

        // Kinesis 精确踩台阶层：路径剖面 + 逐脚钉踏面 + 步态时钟 + 骨盆弹簧。
        public readonly StepState Path = new();
        public readonly StairFoot[] Stance = { new(), new() };
        public readonly GaitClock Gait = new();
        public float Pelvis, PelvisV;

        public Chara()
        {
            for (var i = 0; i < 10; i++) { BasisRot[i] = Quaternion.Identity; Residual[i] = Quaternion.Identity; }
            for (var i = 0; i < 12; i++) EditRot[i] = Quaternion.Identity;
        }
    }

    // ── 钩子 ──────────────────────────────────────────────────────────────────

    /// <summary>由 Plugin 在构造时调一次，好让钩子能脱离每帧循环单独安装（强制测试需要）。</summary>
    public void Attach(IGameInteropProvider gameInterop, ISigScanner sigScanner)
    {
        interop = gameInterop;
        scanner = sigScanner;
    }

    /// <summary>由 Plugin 在构造时调一次：挂上 Kinesis WorldGround（场景模型地面）。</summary>
    internal void AttachWorld(IPluginLog log, IDataManager data)
    {
        worldData = data;
        world ??= new WorldGround(log);
    }

    private bool EnsureHook()
    {
        if (hook != null) return true;
        if (tried) return false;
        if (interop == null || scanner == null) { Status = "未接到游戏服务（插件还没初始化完）"; return false; }
        tried = true;
        try
        {
            nint at = 0;
            var how = "";
            SigIndex = -1;

            // ⓪ 手动指定（/slk addr <RVA>）：运行时不认任何特征码，只按 .pdata 查这个 RVA 所属函数。
            //    留着这条路是因为这台机器上函数的开头被运行时换成了间接跳转桩，
            //    万一自动定位挑错了层次，可以在游戏里一个一个试，不用重新编译。
            if (ForceRva > 0 && Slk.Game.SigScan.FunctionOf(ForceRva, out var ff, out var szf))
            {
                at = ff;
                how = $"手动指定 RVA 0x{ForceRva:X} → 函数 0x{Slk.Game.SigScan.Rva(ff):X}"
                    + $"（长 0x{szf:X}，校验：" + (AcceptAnimFunction(ff, szf) ? "通过" : "未通过") + "）";
            }
            // ① 首选：主锚点（全 .text 唯一，入口被换成跳转桩也不受影响）→ .pdata 反查函数起点。
            else if (Slk.Game.SigScan.TryByAnchor(SurviveAnchor, AcceptAnimFunction, out var fs1, out var n1))
            {
                at = fs1;
                how = "主锚点（" + n1 + "）";
            }
            // ② 次选：更严的中段锚点（入口没被替换时成立）。
            else if (Slk.Game.SigScan.TryByAnchor(BodyAnchor, AcceptAnimFunction, out var fs1b, out var n1b))
            {
                at = fs1b;
                how = "中段锚点（" + n1b + "）";
            }
            // ③ 再次：这个 exe（国服当前 build）里它固定是 RVA 0xD4860。
            //    直取不是"盲挂"—— 必须过 .pdata 查表 + AcceptAnimFunction 校验；
            //    将来游戏更新把那块代码改了，校验不通过，就不会挂到错地方去。
            else if (Slk.Game.SigScan.Known(0xD4860, AcceptAnimFunction, out var fs0, out var sz0))
            {
                at = fs0;
                how = $"内建 RVA 0xD4860 → 函数 0x{Slk.Game.SigScan.Rva(fs0):X}（长 0x{sz0:X}，已校验）";
            }
            // ④ 再次：宽松锚点，同样靠 .pdata + 校验挑。
            else if (Slk.Game.SigScan.TryByAnchor(LooseAnchor, AcceptAnimFunction, out var fs2, out var n2))
            {
                at = fs2;
                how = "宽松锚点（" + n2 + "）";
            }
            // ④ 兜底：老的四条特征码，逐条自扫；命中后一律折回它所属函数的起点再校验。
            //    绝不直接拿命中地址去挂钩 —— 0.8.3 就是拿第 4 条那个宽匹配的 0x40190 挂的，
            //    那是另一个函数（长 0x122，序言 74 24 18），游戏从来不调它。
            else
            {
                for (var k = 0; k < AnimSigs.Length; k++)
                {
                    if (!Slk.Game.SigScan.TryScan(AnimSigs[k], out var raw)) continue;
                    if (!Slk.Game.SigScan.FunctionOf(Slk.Game.SigScan.Rva(raw), out var f, out var sz)) continue;
                    if (!AcceptAnimFunction(f, sz)) continue;
                    at = f;
                    SigIndex = k;
                    how = $"第 {k + 1}/{AnimSigs.Length} 条特征码（RVA 0x{Slk.Game.SigScan.Rva(raw):X}）"
                        + $"→ .pdata 函数起点 0x{Slk.Game.SigScan.Rva(f):X}（长 0x{sz:X}）";
                    break;
                }

                if (at == 0 && Slk.Game.SigScan.TryScanAny(AnimSigs, scanner, out var raw2, out var hit2, out var how2))
                {
                    if (Slk.Game.SigScan.FunctionOf(Slk.Game.SigScan.Rva(raw2), out var f3, out var sz3)
                        && AcceptAnimFunction(f3, sz3))
                    {
                        at = f3;
                        SigIndex = hit2;
                        how = $"{how2}（RVA 0x{Slk.Game.SigScan.Rva(raw2):X}）"
                            + $"→ .pdata 函数起点 0x{Slk.Game.SigScan.Rva(f3):X}（长 0x{sz3:X}）";
                    }
                }
            }

            if (at == 0)
            {
                Status = "找不到游戏的动画更新函数 —— 锚点 + " + AnimSigs.Length + " 条特征码全都对不上"
                         + "（自扫 PE、.pdata 反查、Dalamud 扫描器都试过）。已关闭。\n"
                         + Slk.Game.SigScan.Describe(
                               new[] { SurviveAnchor, BodyAnchor, LooseAnchor }, 0xD4860, 0xD4877, 0xD486A, 0x40190);
                Plugin.Log.Warning("[Slk] 足部IK: " + Status);
                return false;
            }

            hookedAt = at;
            hook = interop.HookFromAddress<AnimUpdateDelegate>(at, Detour);
            hook.Enable();
            Status = $"就绪（{how}，RVA 0x{Slk.Game.SigScan.Rva(at):X}）";

            // 说明入口形态：这台机器上函数开头被运行时换成了 `jmp [0x4000282x]` 这样的间接跳转桩，
            // 这不是异常（游戏自己就这么跑），而是"为什么按序言认函数永远认不出来"的原因。
            var stub = Slk.Game.SigScan.StubInfo(at);
            if (stub.Length > 0) Status += "｜入口 " + stub;

            Plugin.Log.Information($"[Slk] 足部IK: 已钩住游戏动画更新 @ 0x{at:X}（{how}，RVA 0x{Slk.Game.SigScan.Rva(at):X}）");
            return true;
        }
        catch (Exception ex)
        {
            try { hook?.Dispose(); } catch { }
            hook = null;
            Status = "建立钩子失败：" + ex.Message;
            Plugin.Log.Error(ex, "[Slk] 足部IK: 钩子建立失败，本会话关闭");
            return false;
        }
    }

    private void Fail(Exception ex)
    {
        if (Failed) return;
        Failed = true;
        active = false;
        Status = "出错后已停止：" + ex.GetType().Name + " " + ex.Message;
        Plugin.Log.Error(ex, "[Slk] 足部IK: 运行出错，本会话关闭");
        try { Plugin.Print("[足部IK] 运行出错，本会话关闭：" + Status); } catch { }
    }

    // ── 骨架解析 ──────────────────────────────────────────────────────────────

    /// <summary>人形骨架的腿骨名 —— 注意是 a / b / d / e，没有 c。</summary>
    private static readonly byte[][] LegNames =
    {
        "j_asi_a_l"u8.ToArray(), "j_asi_b_l"u8.ToArray(), "j_asi_d_l"u8.ToArray(), "j_asi_e_l"u8.ToArray(),
        "j_asi_a_r"u8.ToArray(), "j_asi_b_r"u8.ToArray(), "j_asi_d_r"u8.ToArray(), "j_asi_e_r"u8.ToArray(),
    };

    private static readonly byte[][] SkirtNames =
    {
        "j_sk_f_a_l"u8.ToArray(), "j_sk_f_a_r"u8.ToArray(), "j_sk_s_a_l"u8.ToArray(), "j_sk_s_a_r"u8.ToArray(),
    };

    /// <summary>Waist bone: Kinesis-style pelvis drop is written into its local translation.</summary>
    private static readonly byte[] WaistName = "n_hara"u8.ToArray();

    private static bool NameIs(hkaBone* bones, int i, ReadOnlySpan<byte> name)
    {
        var p = (byte*)((nint)bones[i].Name.StringAndFlag & ~(nint)1);
        if (p == null) return false;
        for (var k = 0; k < name.Length; k++) if (p[k] != name[k]) return false;
        return p[name.Length] == 0;
    }

    private BoneMap? MapOf(hkaSkeleton* sk)
    {
        var key = (nint)sk;
        var n = sk->Bones.Length;
        if (maps.TryGetValue(key, out var e) && e.Count == n)
        {
            if (e.Map == null) return null;
            if (n > 0 && NameIs(sk->Bones.Data, e.Map.Foot[0], LegNames[2])) return e.Map;
        }
        if (maps.Count > 256) maps.Clear();
        return Build();

        BoneMap? Build()
        {
            BoneMap? r = null;
            try
            {
                if (n < 8 || n > 4096 || sk->Bones.Data == null || sk->ParentIndices.Length != n || sk->ParentIndices.Data == null
                    || sk->ReferencePose.Length != n || sk->ReferencePose.Data == null) { maps[key] = (n, null); return null; }

                var idx = new int[8];
                for (var j = 0; j < 8; j++) idx[j] = -1;
                for (var i = 0; i < n; i++)
                    for (var j = 0; j < 8; j++)
                        if (idx[j] < 0 && NameIs(sk->Bones.Data, i, LegNames[j])) idx[j] = i;
                for (var j = 0; j < 8; j++) if (idx[j] < 0) { maps[key] = (n, null); return null; }

                var parents = sk->ParentIndices.Data;
                for (var f = 0; f < 2; f++)
                {
                    if (!IsAncestor(parents, n, idx[f * 4 + 0], idx[f * 4 + 1])
                        || !IsAncestor(parents, n, idx[f * 4 + 1], idx[f * 4 + 2])
                        || parents[idx[f * 4 + 3]] != idx[f * 4 + 2]) { maps[key] = (n, null); return null; }
                }

                // 从参考姿势累出每根骨的模型空间位置（参考姿势是 T-pose，笔直，最适合量腿长）
                var model = new (Vector3 P, Quaternion R, Vector3 S)[n];
                for (var i = 0; i < n; i++)
                {
                    var l = sk->ReferencePose.Data[i];
                    var lp = new Vector3(l.Translation.X, l.Translation.Y, l.Translation.Z);
                    var lr = new Quaternion(l.Rotation.X, l.Rotation.Y, l.Rotation.Z, l.Rotation.W);
                    var ls = new Vector3(l.Scale.X, l.Scale.Y, l.Scale.Z);
                    int p = parents[i];
                    if (p < 0 || p >= i) model[i] = (lp, lr, ls);
                    else
                    {
                        var (pp, pr, ps) = model[p];
                        model[i] = (pp + Vector3.Transform(lp * ps, pr), Quaternion.Normalize(pr * lr), ps * ls);
                    }
                }

                r = new BoneMap { Count = n };
                for (var f = 0; f < 2; f++)
                {
                    r.Thigh[f] = idx[f * 4 + 0];
                    r.Knee[f] = idx[f * 4 + 1];
                    r.Foot[f] = idx[f * 4 + 2];
                    r.Toe[f] = idx[f * 4 + 3];
                }

                r.Parents = new int[n];
                for (var i = 0; i < n; i++) r.Parents[i] = parents[i];
                for (var i = 1; i < n; i++)
                {
                    if (!NameIs(sk->Bones.Data, i, WaistName)) continue;
                    if (IsAncestor(parents, n, i, r.Thigh[0]) && IsAncestor(parents, n, i, r.Thigh[1])) { r.Waist = i; break; }
                }

                for (var i = 0; i < n; i++)
                {
                    if (r.SkirtF[0] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[0])) r.SkirtF[0] = i;
                    else if (r.SkirtF[1] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[1])) r.SkirtF[1] = i;
                    else if (r.SkirtS[0] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[2])) r.SkirtS[0] = i;
                    else if (r.SkirtS[1] < 0 && NameIs(sk->Bones.Data, i, SkirtNames[3])) r.SkirtS[1] = i;
                }
                for (var f = 0; f < 2; f++)
                {
                    if (r.SkirtF[f] >= 0 && (IsAncestor(parents, n, r.Thigh[0], r.SkirtF[f]) || IsAncestor(parents, n, r.Thigh[1], r.SkirtF[f]))) r.SkirtF[f] = -1;
                    if (r.SkirtS[f] >= 0 && (IsAncestor(parents, n, r.Thigh[0], r.SkirtS[f]) || IsAncestor(parents, n, r.Thigh[1], r.SkirtS[f]))) r.SkirtS[f] = -1;
                }

                var leg = 0f;
                var stand = 0f;
                for (var f = 0; f < 2; f++)
                {
                    leg += Vector3.Distance(model[r.Thigh[f]].P, model[r.Knee[f]].P)
                         + Vector3.Distance(model[r.Knee[f]].P, model[r.Foot[f]].P);
                    stand += model[r.Foot[f]].P.Y;
                }
                r.LegLength = leg * 0.5f;
                r.StandAnkle = stand * 0.5f;
                r.StandToe = (model[r.Toe[0]].P.Y + model[r.Toe[1]].P.Y) * 0.5f;

                var fw = Vector3.Zero;
                for (var f = 0; f < 2; f++) fw += model[r.Toe[f]].P - model[r.Foot[f]].P;
                fw.Y = 0f;
                var fwOk = fw.Length() > 1e-4f && float.IsFinite(fw.X + fw.Z);
                if (fwOk) r.Forward = Vector3.Normalize(fw);

                if (!fwOk || !(r.LegLength > 0.05f) || !float.IsFinite(r.StandAnkle) || r.StandAnkle > 0.5f * r.LegLength) r = null;
            }
            catch { r = null; }
            maps[key] = (n, r);
            return r;
        }
    }

    private static bool IsAncestor(short* parents, int n, int a, int b)
    {
        for (int i = b, guard = 0; i >= 0 && i < n && guard < 64; i = parents[i], guard++)
            if (i == a) return true;
        return false;
    }

    private bool TryPose(GameObject* o, out RenderSkeleton* skel, out hkaPose* pose, out BoneMap? map, out CharacterBase* cb)
    {
        skel = null; pose = null; map = null; cb = null;
        var d = o->DrawObject;
        if (d == null || d->Object.GetObjectType() != SceneObjectType.CharacterBase) return false;
        cb = (CharacterBase*)d;
        if (cb->GetModelType() != CharacterBase.ModelType.Human) return false;
        skel = cb->Skeleton;
        if (skel == null || skel->PartialSkeletonCount < 1 || skel->PartialSkeletons == null) return false;
        pose = skel->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null) return false;
        map = MapOf(pose->Skeleton);
        if (map == null) return false;
        if (pose->ModelPose.Data == null || pose->ModelPose.Length < map.Count || pose->LocalPose.Length < map.Count) return false;
        return true;
    }

    private static Vector3 V(in FFXIVClientStructs.Havok.Common.Base.Math.Vector.hkVector4f v) => new(v.X, v.Y, v.Z);
    private static Vector3 N(in FFXIVClientStructs.FFXIV.Common.Math.Vector3 v) => new(v.X, v.Y, v.Z);
    private static Quaternion N(in FFXIVClientStructs.FFXIV.Common.Math.Quaternion q) => new(q.X, q.Y, q.Z, q.W);
    private static Quaternion Q(in FFXIVClientStructs.Havok.Common.Base.Math.Quaternion.hkQuaternionf q) => new(q.X, q.Y, q.Z, q.W);

    private static void SetRot(hkQsTransformf* t, Quaternion q)
    {
        q = Quaternion.Normalize(q);
        t->Rotation.X = q.X; t->Rotation.Y = q.Y; t->Rotation.Z = q.Z; t->Rotation.W = q.W;
    }

    private static Vector3 ToWorld(RenderSkeleton* s, Vector3 p)
        => N(s->Transform.Position) + Vector3.Transform(p * N(s->Transform.Scale), N(s->Transform.Rotation));

    private bool Standing(hkaPose* pose, BoneMap map)
    {
        var d = pose->ModelPose.Data;
        if (!(map.LegLength > 1e-3f)) return false;
        for (var f = 0; f < 2; f++)
        {
            var hip = d[map.Thigh[f]].Translation.Y;
            var ankle = d[map.Foot[f]].Translation.Y;
            if (!float.IsFinite(hip + ankle)) return false;
            if (hip - ankle < StandingHip * map.LegLength || MathF.Abs(ankle - map.StandAnkle) > StandingAnkle * map.LegLength) return false;
        }
        return true;
    }

    private static float MoveTowards(float from, float to, float maxStep)
        => from + Math.Clamp(to - from, -maxStep, maxStep);

    /// <summary>5 个数取中值（滑窗滤波器）：1~2 帧的尖峰不会进入输出。</summary>
    private static float Median5(float[] buf, int off)
    {
        Span<float> a = stackalloc float[5];
        for (var i = 0; i < 5; i++) a[i] = buf[off + i];
        for (var i = 1; i < 5; i++)
        {
            var v = a[i]; var j = i - 1;
            while (j >= 0 && a[j] > v) { a[j + 1] = a[j]; j--; }
            a[j + 1] = v;
        }
        return a[2];
    }

    private static void SeedRaw(Chara c, int f, float gh, float gt)
    {
        var off = f * Chara.FuseWindow;
        var ok = float.IsFinite(gh) && float.IsFinite(gt);
        for (var i = 0; i < Chara.FuseWindow; i++) { c.RawHeel[off + i] = ok ? gh : float.NaN; c.RawToe[off + i] = ok ? gt : float.NaN; }
        c.RawAt[f] = 0;
        c.RawCount[f] = ok ? Chara.FuseWindow : 0;
    }

    private static float SideOf(Vector3 normal, Vector3 heelToToe)
    {
        heelToToe.Y = 0f;
        var l = heelToToe.Length();
        return l > 1e-4f ? LegIk.SideRise(normal, LegIk.Right(heelToToe / l)) : 0f;
    }

    /// <summary>从脚上方 RayAbove 米往下打一条射线，取地面高度与法线。</summary>
    private float Ray(float x, float bodyY, float z, out Vector3 normal, float length)
    {
        normal = Vector3.UnitY;
        var o = new Vector3(x, bodyY + RayAbove, z);
        if (BGCollisionModule.RaycastMaterialFilter(o, new Vector3(0f, -1f, 0f), out var hit, length)
            && float.IsFinite(hit.Point.Y))
        {
            Vector3 n = hit.Normal;
            if (float.IsFinite(n.X + n.Y + n.Z) && n.Y > 0.5f) normal = Vector3.Normalize(n);
            return hit.Point.Y;
        }
        return float.NaN;
    }

    /// <summary>
    /// Kinesis <c>ITerrainProbe</c> 的 Slk 实现（对照 Kinesis Adapter/TerrainLayer.cs 的 Actor.Sample）：
    /// ① 在指定 XZ 从 rootY+RayAbove 向下打 RayLength 的竖直射线 —— 这是游戏的**碰撞面**，
    ///    在楼梯上它是一条平滑斜坡；
    /// ② 非根采样点（point != 0）再查 <see cref="WorldGround"/>：从场景 BgPart / 地形 plate 模型网格里
    ///    取该 XZ 上最高的可站立表面（真实踏面）。当模型高度与碰撞高度差超过 agreement 时以模型为准。
    /// StepState 的 8 点剖面、下一级踏面预测、脚踝/脚趾的 GHeel/GToe 全部走这里；
    /// 没有 ② 的话剖面永远只看到斜坡 → StepState 判定「连续斜坡不算楼梯段」直接放弃 → 又变回踩假斜坡。
    /// </summary>
    private sealed class Probe : ITerrainProbe
    {
        private readonly FootIk ik;
        public Probe(FootIk ik) { this.ik = ik; }
        /// <summary>最近一次 Sample 是否被模型高度替换（调用后立刻读）。</summary>
        public bool Replaced { get; private set; }

        public TerrainHit Sample(int point, Vector3 at, float rootY, float agreement)
        {
            Replaced = false;
            if (!float.IsFinite(at.X + at.Z + rootY)) return new TerrainHit(float.NaN, Vector3.UnitY);
            var y = ik.Ray(at.X, rootY, at.Z, out var n, ik.RayLength);
            var w = ik.world;
            if (point != 0 && ik.StairsOn && ik.StairModels && w != null && float.IsFinite(y)
                && w.Ground(at.X, at.Z, y, out var h, out var hn))
            {
                if (MathF.Abs(h - y) > agreement)
                {
                    Replaced = true;
                    ik.worldUses++;
                    return new TerrainHit(h, hn);
                }
            }
            return new TerrainHit(y, n);
        }
        /// <summary>直接问模型层（不做 agreement 判定）：该 XZ 在碰撞高度附近有没有模型踏面。</summary>
        public bool ModelAt(float x, float z, float collision, out float height, out Vector3 normal)
        {
            height = float.NaN; normal = Vector3.UnitY;
            var w = ik.world;
            if (!ik.StairsOn || !ik.StairModels || w == null || !float.IsFinite(x + z + collision)) return false;
            if (!w.Ground(x, z, collision, out var h, out var hn) || !float.IsFinite(h)) return false;
            height = h; normal = hn; return true;
        }
    }

    private readonly Probe probe;
    public FootIk() { probe = new Probe(this); }

    // ── 每帧：收集角色与地面 ──────────────────────────────────────────────────

    public void Frame(IGameInteropProvider interop, ISigScanner scanner, bool on, bool othersToo, float skirt,
                      float dt, bool aloft, bool emotes, bool walk)
    {
        skirtFollow = float.IsFinite(skirt) ? Math.Clamp(skirt, 0f, 1f) : 0.7f;
        emotesOn = emotes;
        frame++;
        frameThread = Environment.CurrentManagedThreadId;
        if (!float.IsFinite(dt) || dt <= 0f) dt = 1f / 60f;
        frameDt = MathF.Min(dt, 0.25f);
        CallsPerFrame = callsThisFrame;
        callsThisFrame = 0;

        if (forceLeft > 0)
        {
            forceLeft--;
            if (forceLeft == 0) FlushForceReport();
        }

        if (!on || Failed || !EnsureHook())
        {
            if (active || chars.Count > 0) Release();
            active = false;
            try { world?.Frame(false, false, 0, worldPoints, worldData!); LastWorldStatus = world?.Status ?? "未挂接"; } catch { }
            return;
        }

        FrameCalls++;

        try
        {
            lock (gate)
            {
                others = othersToo;
                playerAloft = aloft;
                walking = walk;
                LargestLift = largestLift; LargestDrop = largestDrop; Adjusting = adjusting;
                largestLift = 0f; largestDrop = 0f; adjusting = 0;
                WalkingNow = walkingNow;
                walkingNow = 0;

                var mgr = GameObjectManager.Instance();
                if (mgr == null) { try { world?.Frame(false, false, 0, worldPoints, worldData!); LastWorldStatus = world?.Status ?? "未挂接"; } catch { } ReleaseLocked(); return; }
                var objects = mgr->Objects.IndexSorted;
                player = objects.Length > 0 ? objects[0].Value : null;
                if (player == null) { try { world?.Frame(false, false, 0, worldPoints, worldData!); LastWorldStatus = world?.Status ?? "未挂接"; } catch { } ReleaseLocked(); return; }
                RaysLastFrame = 0;
                CheckKept(objects);

                want.Clear();
                want.Add((nint)player);

                if (others)
                {
                    pick.Clear();
                    var pp = N(player->Position);
                    for (var i = 1; i < objects.Length; i++)
                    {
                        var o = objects[i].Value;
                        if (o == null || !IsCharacterKind(o) || o->DrawObject == null || !o->DrawObject->IsVisible) continue;
                        var d2 = Vector3.DistanceSquared(N(o->Position), pp);
                        if (d2 < OthersRange * OthersRange && float.IsFinite(d2)) pick.Add(((nint)o, d2));
                    }
                    pick.Sort((a, b) => a.D2.CompareTo(b.D2));
                    for (var i = 0; i < pick.Count && i < MaxOthers; i++) want.Add(pick[i].Key);
                }

                // Kinesis WorldGround：把角色周围的 BgPart / 地形 plate 模型烘成真实踏面高度场（每帧一次，后台读模型）。
                worldPoints.Clear();
                foreach (var key in want) worldPoints.Add(N(((GameObject*)key)->Position));
                if (world != null && worldData != null)
                {
                    try
                    {
                        world.Frame(StairsOn && StairModels && worldPoints.Count > 0, true, Territory, worldPoints, worldData);
                        LastWorldStatus = world.Status; LastWorldPieces = world.Pieces; LastWorldParts = world.Parts; LastWorldWaiting = world.Waiting;
                    }
                    catch (Exception ex) { LastWorldStatus = "异常: " + ex.Message; }
                }

                gone.Clear();
                foreach (var (key, c) in chars)
                {
                    var o = c.Index < objects.Length ? objects[c.Index].Value : null;
                    if (o == null || (nint)o != key || o->EntityId != c.EntityId || !want.Contains(key)) gone.Add(key);
                }
                foreach (var k in gone) chars.Remove(k);

                foreach (var key in want)
                {
                    var o = (GameObject*)key;
                    if (!chars.TryGetValue(key, out var c))
                    {
                        c = new Chara { EntityId = o->EntityId, Index = o->ObjectIndex };
                        chars[key] = c;
                    }
                    Prepare(o, c);
                }
                Characters = chars.Count;
                active = true;
            }
        }
        catch (Exception ex) { Fail(ex); Release(); }
    }

    private static bool IsCharacterKind(GameObject* o)
    {
        var k = o->ObjectKind;
        return k == GameObjectKind.Pc || k == GameObjectKind.BattleNpc || k == GameObjectKind.EventNpc
            || k == GameObjectKind.Companion || k == GameObjectKind.Retainer;
    }

    private void Prepare(GameObject* o, Chara c)
    {
        var pos = N(o->Position);
        if (!float.IsFinite(pos.X + pos.Y + pos.Z)) { c.Eligible = false; c.HaveRays = false; return; }
        var yUp = c.HavePos ? pos.Y - c.LastPos.Y : 0f;
        // 周期性自检：不依赖位移，每 8 帧强制刷新碰撞网格与射线缓存。
        var heartbeat = LowGround && frame % ProbeIntervalFrames == 0;

        if (c.HavePos)
        {
            var dx = pos.X - c.LastPos.X;
            var dz = pos.Z - c.LastPos.Z;
            var dist = MathF.Sqrt(dx * dx + dz * dz);
            if (dist > 4f || MathF.Abs(pos.Y - c.LastPos.Y) > 1.5f)
            {
                c.Plan.Reset();
                ResetSolve(c);
                c.Airborne = false; c.UpFrames = 0; c.AirDownFrames = 0;
                c.HaveFwd = false; c.TurnSpeed = 0f; c.Turning = 0f;
                c.ExactHoldY[0] = c.ExactHoldY[1] = float.NaN;
                c.ExactHoldFrame[0] = c.ExactHoldFrame[1] = -100;
                c.Speed = 0f; c.Vel = default; c.Grad = default; c.HavePrevAt = false;
            }
            else
            {
                var k = 1f - MathF.Exp(-frameDt / 0.1f);
                c.Speed += (dist / frameDt - c.Speed) * k;
                c.Vel += (new Vector2(dx, dz) / frameDt - c.Vel) * k;
                if (dist > 0.005f)
                {
                    var g = new Vector2(dx, dz) / dist * Math.Clamp((pos.Y - c.LastPos.Y) / dist, -1.5f, 1.5f);
                    c.Grad += (g - c.Grad) * (1f - MathF.Exp(-frameDt / 0.25f));
                }
                if (!float.IsFinite(c.Speed + c.Vel.X + c.Vel.Y + c.Grad.X + c.Grad.Y))
                {
                    c.Speed = 0f; c.Vel = default; c.Grad = default;
                }
            }
        }
        c.LastPos = pos;
        c.HavePos = true;
        c.SpeedWeight = 1f - LegIk.SmoothStep(StandSpeed, WalkSpeed, c.Speed);
        c.Moving = walking ? LegIk.SmoothStep(StandSpeed, WalkSpeed, c.Speed) : 0f;


        var ch = (CsCharacter*)o;
        var m = ch->Mode;
        var emote = emotesOn && (m == CharacterModes.EmoteLoop || m == CharacterModes.InPositionLoop || m == CharacterModes.Performance);
        var jumping = ch->IsJumping();
        // 腾空判定：游戏的 Jumping/InFlight 标记之外，再补一条"连续两帧向上抬升"。
        // 上台阶只跳一帧就被下一帧的持平打断，不会误判；真正起跳会持续上升多帧。
        // 一旦判为腾空：本帧立刻暂停 IK 并把视觉下压清零（不能等弹簧慢慢衰减，否则跳跃被按在地上）。
        // 上坡时 Position.Y 每帧都在涨：不能把「在爬坡」当成起跳。只有脚下确实悬空（根射线够不着 / 地面明显低于身体）
        // 时，连续上升才算腾空；根射线贴着脚底时，Y 上升是地形本身在升（上坡 / 台阶 / 升降台）。
        var rising = yUp > AirUp;
        float rootNow = float.NaN;
        if (rising || c.Airborne) rootNow = Ray(pos.X, pos.Y, pos.Z, out _, RayLength);
        var onGroundNow = float.IsFinite(rootNow) && pos.Y - rootNow <= AirGap;
        c.UpFrames = rising && !onGroundNow ? c.UpFrames + 1 : 0;
        if (jumping || (o == player && playerAloft) || c.UpFrames >= 2)
        {
            c.Airborne = true;
            c.AirDownFrames = 0;
        }
        else if (c.Airborne)
        {
            c.AirDownFrames = yUp <= AirDown || onGroundNow ? c.AirDownFrames + 1 : 0;
        }
        var airborne = c.Airborne;
        var eligible = (m == CharacterModes.Normal || m == CharacterModes.Carrying || m == CharacterModes.AnimLock || emote)
                       && !jumping && !airborne && !(o == player && playerAloft);

        c.HaveRays = false;
        if (!TryPose(o, out var skel, out var pose, out var map, out _)) { c.Eligible = false; return; }
        PoseOk++;

        var t = skel->Transform;
        var up = Vector3.Transform(Vector3.UnitY, N(t.Rotation));
        if (!(up.Y > 0.995f) || !(t.Scale.Y > 0.05f && t.Scale.Y < 20f)) eligible = false;
        // 原地转身活动量：用模型朝向角速度驱动，不依赖 Position 位移。
        var fwdNow = Vector3.Transform(map!.Forward, N(t.Rotation));
        fwdNow.Y = 0f;
        var fwdLen = MathF.Sqrt(fwdNow.X * fwdNow.X + fwdNow.Z * fwdNow.Z);
        if (fwdLen > 1e-3f && float.IsFinite(fwdLen))
        {
            fwdNow /= fwdLen;
            if (c.HaveFwd)
            {
                var ang = MathF.Acos(Math.Clamp(Vector3.Dot(c.LastFwd, fwdNow), -1f, 1f)) / MathF.Max(frameDt, 1e-3f);
                if (float.IsFinite(ang) && ang < 20f)
                    c.TurnSpeed += (ang - c.TurnSpeed) * (1f - MathF.Exp(-frameDt / 0.08f));
                else c.TurnSpeed = 0f;
            }
            c.LastFwd = fwdNow;
            c.HaveFwd = true;
            c.Turning = walking ? LegIk.SmoothStep(0.25f, 1.2f, c.TurnSpeed) : 0f;
        }
        else { c.Turning = 0f; c.HaveFwd = false; }
        if (eligible && emote && !Standing(pose, map!)) eligible = false;
        // 腾空/起跳帧仍走完射线与诊断更新，但不参与 IK 和下沉。
        if (!eligible && c.Plan.W <= 0f && !airborne) { c.Eligible = false; return; }

        var model = pose->ModelPose.Data;
        Span<Vector3> at = stackalloc Vector3[5];
        at[0] = pos;
        for (var f = 0; f < 2; f++)
        {
            at[1 + f * 2] = ToWorld(skel, V(model[map!.Foot[f]].Translation));
            at[2 + f * 2] = ToWorld(skel, V(model[map.Toe[f]].Translation));
        }

        // 迈步中脚趾的世界位置会滞后，加一点水平预测，让射线跟得上落脚点
        for (var i = 1; i < 5; i++)
        {
            var cur = at[i];
            if (c.HavePrevAt && float.IsFinite(c.PrevAt[i].X + c.PrevAt[i].Z))
            {
                var d = cur - c.PrevAt[i];
                d.Y = 0f;
                if (d.Length() < 0.3f) at[i] = cur + d;
            }
            c.PrevAt[i] = cur;
        }
        c.HavePrevAt = true;

        // 自检帧强制让射线缓存过期（即使人完全没动）
        if (heartbeat)
        {
            for (var i = 0; i < 5; i++) if (c.RayDone[i]) c.RayAge[i] = 100;
        }
        for (var i = 0; i < 5; i++)
        {
            var p = at[i];
            if (!float.IsFinite(p.X + p.Z)) { c.Eligible = false; return; }
            var r = c.RayAt[i];
            var dh = MathF.Abs(p.X - r.X) + MathF.Abs(p.Z - r.Z);
            var dy = MathF.Abs(pos.Y - r.Y);
            // 缓存年龄与"上次真正发射射线"的年龄分开记：
            // 旧实现 miss 时 continue，RayAge 也不再增长，于是缓存旧值看起来和刚命中一模一样。
            c.RayTryAge[i]++;
            if (c.RayDone[i]) c.RayAge[i]++;
            if (!c.RayDone[i] || dh > RayRecheckDh || dy > RayRecheckDy || c.RayAge[i] > RayMaxAge || c.RayTryAge[i] > RayMaxAge)
            {
                c.RayTryAge[i] = 0;
                // 根点（i=0）用原版长度（根平面语义不变）；脚（i≥1）用加长射线去够低处平台（悬空脚吸脚用）
                var raw = Ray(p.X, pos.Y, p.Z, out var nrm, i == 0 ? RayLength : FootRayLength);
                c.RayHitLast[i] = float.IsFinite(raw);
                // 射线没打到地面（跳起的那一瞬间身体升过射线够得着的高度、腾空、或脚下是坑）：
                // 这不是"地面高度 = NaN"，只是**这一帧没有读数**。以前把 NaN 直接写进 Ground，
                // 一路传到 FootPlan 的 Math.Clamp(NaN) 再传进 LegIk.Solve 的 !(dl > 1e-6f) 兜底，
                // 目标踝点被贴到离髋 minR 的位置 → 两条腿在起跳瞬间整个折叠吸附到髋上。
                // 现在：沿用上一次有效读数，但记录 miss 次数与缓存年龄，诊断里必须能看出它已经不是新读数。
                if (!float.IsFinite(raw)) { c.RayMisses[i]++; continue; }
                c.RayMisses[i] = 0;
                // ── 去离群 ────────────────────────────────────────────────────
                // 人几乎没挪、身体高度也没变，读数却跳了 25 cm 以上：多半是射线擦到了台阶立面、
                // 树根、箱子边缘。直接吃下去会让脚掌在一两帧里突然翘一下 —— 这是"手感毛刺"的
                // 主要来源。先沿用上一帧，等真的走到新地方再接受。连续 8 次都这样就认账。
                if (RayFilter && c.RayDone[i] && dh < 0.05f && dy < 0.01f && c.RayRejects[i] < OutlierMaxFrames
                    && float.IsFinite(raw) && float.IsFinite(c.Ground[i]) && MathF.Abs(raw - c.Ground[i]) > OutlierThreshold)
                {
                    c.RayRejects[i]++;
                    Outliers++;
                    continue;               // 连 RayAt 都不更新，下一帧原样再试
                }
                if (c.RayRejects[i] > 0 && MathF.Abs(raw - c.Ground[i]) <= OutlierThreshold) c.RayRejects[i] = 0;
                c.RayGround[i] = raw;
                c.RayNormal[i] = nrm;
                c.RayAt[i] = new Vector3(p.X, pos.Y, p.Z);
                c.Ground[i] = raw;
                c.Normal[i] = nrm;
                c.RayAge[i] = 0;
                c.RayDone[i] = true;
                RaysLastFrame++;
            }
        }

        // 本地玩家：刷新精确碰撞网格（3 m 盒，按移动/时间节流）并用真实三角形求根平面 + 脚底支撑面。
        var exact = false;
        if (o == player)
        {
            // 心跳自检帧强制重扫（不依赖移动距离/旧缓存年龄）
            RefreshExactMesh(pos, heartbeat);
            exact = ExactMesh && groundMeshValid && groundTriCount > 0;
        }

        // ── 根地面之下的第二意见（原版用屏幕深度，我们没有） ────────────────────
        // 下台阶时，根位置的射线常常还打在上面那一级，于是"根地面"比实际落脚点高，
        // 落脚规划就认为"脚比地面低"，不给出下压 —— 身体不跟着沉，看着就是"没生效"。
        // 原版靠 ReShade 送来的屏幕深度解决。这里用一只更朴素的办法：拿两只脚各自
        // 打到的地面里最低的那个当"根底下真正的地面"。站在平地上它们相等 → 完全不影响。
        var lowest = float.PositiveInfinity;
        for (var i = 1; i < 5; i++) if (float.IsFinite(c.Ground[i])) lowest = MathF.Min(lowest, c.Ground[i]);
        c.SpanL = Horizontal(at[2] - at[1]);
        c.SpanR = Horizontal(at[4] - at[3]);

        if (exact)
        {
            c.ExactUsed = true;
            // 根平面：在逻辑位置附近 ±0.28 m 内找最近的真实碰撞表面；找不到（脚下悬空/边沿外）就用 Position.Y。
            if (QueryExactRoot(pos, out var exactRoot))
            {
                c.RootFallback = false;
                c.RootGround = exactRoot;
                c.Ground[0] = exactRoot;
            }
            else
            {
                c.RootFallback = true;
                c.RootGround = pos.Y;
            }

            // 脚：用 4×3 足迹在真实碰撞三角形上求每只脚的支撑平面（含滞回，避免边沿/平台间抖动）。
            var fallbackFwd = Vector3.Transform(map!.Forward, N(t.Rotation));
            fallbackFwd.Y = 0f;
            for (var f = 0; f < 2; f++)
            {
                var okF = QueryExactFoot(c, f, at[1 + f * 2], at[2 + f * 2], pos.Y, fallbackFwd,
                                         out var heel, out var toe, out var nrm, out var hits);
                c.ExactFootOk[f] = okF;
                c.ExactHits[f] = okF ? hits : 0;
                c.ExactShare[f] = okF ? hits / (float)FootSamples : 0f;
                if (okF)
                {
                    c.Ground[1 + f * 2] = heel;
                    c.Ground[2 + f * 2] = toe;
                    c.Normal[1 + f * 2] = nrm;
                    c.ExactHeel[f] = new Vector3(at[1 + f * 2].X, heel, at[1 + f * 2].Z);
                    c.ExactToe[f] = new Vector3(at[2 + f * 2].X, toe, at[2 + f * 2].Z);
                }
                else
                {
                    // 精确足迹一个采样都没命中：不能沿用上一帧的平台高度（那会把脚钉在已离开的平台上）。
                    c.Ground[1 + f * 2] = float.NaN;
                    c.Ground[2 + f * 2] = float.NaN;
                    c.ExactShare[f] = 0f;
                }
            }
            lowest = float.PositiveInfinity;
            for (var i = 1; i < 5; i++) if (float.IsFinite(c.Ground[i])) lowest = MathF.Min(lowest, c.Ground[i]);
        }
        else
        {
            c.ExactUsed = false;
            c.ExactFootOk[0] = c.ExactFootOk[1] = false;
            c.ExactHits[0] = c.ExactHits[1] = 0;
            // 根射线长期打不中时，绝不能一直沿用加载当天的旧地面。Position.Y 是游戏逻辑脚平面，
            // 在围栏/高台上它仍代表"站在哪里"；只在根射线连续 miss 后用它兜底。
            var rootFresh = c.RayDone[0] && c.RayMisses[0] == 0 && float.IsFinite(c.Ground[0])
                            && MathF.Abs(c.Ground[0] - pos.Y) <= 0.25f;
            c.RootFallback = !rootFresh && (!c.RayDone[0] || c.RayMisses[0] >= 10);
            c.RootGround = rootFresh ? c.Ground[0] : (c.RootFallback ? pos.Y : c.Ground[0]);
        }
        c.GroundSeen = float.IsFinite(lowest) ? lowest : float.NaN;
        c.SupportPinned = -1;

        // 单脚站高台：两根脚射线/足迹都探到下方平台时，较高的那只其实是支撑脚。
        // 走动时也保留保护（不再被 Moving<0.05 关掉）；用滞回避免两只脚高度接近时来回切换。
        // 只改规划输入，不改游戏 Position，也不改诊断里的原始射线读数。
        // 仅在回退射线的旧模式下保留；精确网格模式下脚底 4×3 足迹本身就能分辨两个平台，
        // 再强行把某只脚"钉"回 rootGround 会在楼梯/平台交界处凭空造出 25 cm 以上的高差，把人和脚一起拽进地里。
        if (c.RootFallback && LowGround && !c.ExactUsed && !airborne)
        {
            var lh = c.RayDone[1] && c.RayMisses[1] < 10 ? c.Ground[1] : float.NaN;
            var rh = c.RayDone[3] && c.RayMisses[3] < 10 ? c.Ground[3] : float.NaN;
            if (float.IsFinite(lh) && float.IsFinite(rh) && lh < c.RootGround - 0.25f && rh < c.RootGround - 0.25f)
            {
                var pick = lh >= rh ? 0 : 1;
                if (c.SupportPinHeld >= 0 && c.SupportPinHeld != pick)
                {
                    var heldY = c.SupportPinHeld == 0 ? lh : rh;
                    var pickY = pick == 0 ? lh : rh;
                    if (pickY - heldY < 0.08f) pick = c.SupportPinHeld;
                }
                c.SupportPinned = pick;
                c.SupportPinHeld = pick;
            }
            else c.SupportPinHeld = -1;
        }
        else c.SupportPinHeld = -1;

        // 落地复位：不再 Jumping/Aloft、连续两帧没有向上抬升、且根地面重新回到逻辑位置 12 cm 内。
        if (c.Airborne && !jumping && !(o == player && playerAloft) && c.UpFrames == 0 && c.AirDownFrames >= 2
            && float.IsFinite(c.RootGround) && MathF.Abs(c.RootGround - pos.Y) <= 0.12f)
        {
            c.Airborne = false;
            c.AirDownFrames = 0;
            airborne = false;
        }
        if (airborne) eligible = false;

        if (!float.IsFinite(c.RootGround) || MathF.Abs(c.RootGround - pos.Y) > 0.25f) eligible = false;
        c.HaveRays = float.IsFinite(c.RootGround);
        c.Eligible = eligible;
        if (eligible) EligibleSeen++;

        // 空中：立即清空规划状态与视觉下压，让 StepSmoother 的 Extra 当帧归零。
        if (airborne)
        {
            c.Plan.Reset();
            ResetSolve(c);
            c.VisualDrop = 0f;
        }

        // 诊断固定盯本地玩家：others 开启时，字典最后一个 NPC 会把全局 Last* 覆盖掉，
        // 用户看到的就不是自己。这里在 Prepare 更新，即使本帧没进 Solve 也能看到闸门状态。
        if (o == player)
        {
            LastPlayerFrame = frame;
            LastGRoot = c.Ground[0];
            LastGHeelL = c.Ground[1];
            LastGToeL = c.Ground[2];
            LastGHeelR = c.Ground[3];
            LastGToeR = c.Ground[4];
            LastPosY = pos.Y;
            LastMode = m.ToString();
            LastJumping = jumping;
            LastAirborne = airborne;
            LastProbe = heartbeat;
            LastEligible = eligible;
            if (airborne)
            {
                LastDropSpec = "空中：IK 与下沉已暂停（落地后恢复）";
                LastShiftL = LastShiftR = 0f;
                LastDrop = LastDropTarget = 0f;
                LastW = 0f;
            }
            LastHaveRays = c.HaveRays;
            LastRootFallback = c.RootFallback;
            LastSupportPinned = c.SupportPinned;
            LastEffectiveRoot = c.RootGround;
            LastUpL = (model[map!.Foot[0]].Translation.Y - map.StandAnkle) / map.LegLength;
            LastRayInfo = "根" + RayState(c, 0)
                + "｜左跟" + RayState(c, 1) + " 左趾" + RayState(c, 2)
                + "｜右跟" + RayState(c, 3) + " 右趾" + RayState(c, 4);
            LastMeshValid = groundMeshValid && groundTriCount > 0;
            LastMeshTris = groundTriCount;
            LastMeshSeq = groundMeshSeq;
            LastMeshMs = (float)groundMeshMs;
            LastMeshAge = (int)(frame - groundMeshRefreshFrame);
            LastExactUsed = c.ExactUsed;
            LastExactFootL = c.ExactFootOk[0];
            LastExactFootR = c.ExactFootOk[1];
            LastExactHitsL = c.ExactHits[0];
            LastExactHitsR = c.ExactHits[1];
            c.HavePreview = true;
            for (var i = 0; i < 5; i++)
            {
                var from = new Vector3(at[i].X, pos.Y + RayAbove, at[i].Z);
                var length = i == 0 ? RayLength : FootRayLength;
                var rayY = c.RayGround[i];
                c.PreviewRayStart[i] = from;
                c.PreviewRayValid[i] = c.RayDone[i] && float.IsFinite(rayY);
                c.PreviewRayCached[i] = c.RayMisses[i] > 0 || c.RayAge[i] > 30;
                c.PreviewRayEnd[i] = c.PreviewRayValid[i]
                    ? new Vector3(c.RayAt[i].X, rayY, c.RayAt[i].Z)
                    : new Vector3(from.X, from.Y - length, from.Z);
            }
            scanOrigin = pos;
        }
    }

    // ── 精确碰撞网格：收集、根平面、脚底足迹平面 ─────────────────────────────

    /// <summary>刷新本地玩家的真实地面三角形缓存（3 m × 3.7 m 盒）。按移动 0.30 m / 高度 0.20 m / 5 帧节流。</summary>
    private void RefreshExactMesh(Vector3 pos, bool force = false)
    {
        if (!ExactMesh) { groundMeshValid = false; return; }
        var dx = pos.X - groundMeshCenter.X;
        var dz = pos.Z - groundMeshCenter.Z;
        var dy = MathF.Abs(pos.Y - groundMeshCenter.Y);
        var age = frame - groundMeshRefreshFrame;
        var movedSq = dx * dx + dz * dz;
        if (groundMeshValid)
        {
            // 移动/高度变化时每 MeshMoveFrames 帧刷新；原地不动降到每 MeshIdleFrames 帧刷新一次，降低场景遍历开销。
            var interval = (movedSq > MeshTinyMove * MeshTinyMove || dy > MeshTinyHeight) ? MeshMoveFrames : MeshIdleFrames;
            if (!force && movedSq <= MeshMoveDist * MeshMoveDist && dy <= MeshHeightDist && age < interval) return;
        }
        else if (frame - groundMeshFailedFrame < MeshFailCooldown) return;

        var min = new Vector3(pos.X - MeshHalf, pos.Y - 2.45f, pos.Z - MeshHalf);
        var max = new Vector3(pos.X + MeshHalf, pos.Y + 1.25f, pos.Z + MeshHalf);
        groundVerts.Clear();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var ok = GroundMesh.TryCollect(min, max, groundVerts, MeshMaxTris);
        sw.Stop();
        groundMeshMs = sw.Elapsed.TotalMilliseconds;
        if (!ok || groundVerts.Count < 3)
        {
            groundMeshValid = false;
            groundMeshFailedFrame = frame;
            groundTriCount = 0;
            return;
        }
        var need = groundVerts.Count / 3;
        if (groundTris.Length < need) groundTris = new GroundTri[Math.Max(need, 256)];
        groundTriCount = GroundMesh.Build(groundVerts, groundTris);
        if (groundTriCount <= 0)
        {
            groundMeshValid = false;
            groundMeshFailedFrame = frame;
            return;
        }
        groundMeshValid = true;
        groundMeshCenter = pos;
        groundMeshRefreshFrame = frame;
        groundMeshSeq++;
    }

    /// <summary>根平面：在逻辑位置及周围 8 个偏移点找 ±0.28 m 内最接近 Position.Y 的真实碰撞表面。</summary>
    private bool QueryExactRoot(Vector3 pos, out float rootY)
    {
        rootY = float.NaN;
        var tris = groundTris.AsSpan(0, groundTriCount);
        const float band = 0.28f;
        var best = float.PositiveInfinity;
        for (var i = 0; i < RootOffX.Length; i++)
        {
            var ox = RootOffX[i];
            var oz = RootOffZ[i];
            if (!GroundMesh.FindNearestLevel(tris, pos.X + ox, pos.Z + oz, pos.Y, band, out var y, out _)) continue;
            var d = MathF.Abs(y - pos.Y);
            if (d < best) { best = d; rootY = y; }
        }
        return float.IsFinite(rootY);
    }

    private static int FindRoot(Span<int> parent, int i)
    {
        while (parent[i] != i) { parent[i] = parent[parent[i]]; i = parent[i]; }
        return i;
    }

    /// <summary>
    /// 用脚底足迹（沿踝→趾 4 站 × 横向 3 点 = 12 等份，每份约 8.3%）在真实碰撞三角形上求这只脚的支撑面：
    ///   - 聚类只沿**足迹网格的相邻采样**做高度连续性合并（上下站 / 左右列，约 45° 坡度以内），
    ///     绝不做跨距离两两合并 —— 旧算法任意两点只要 |dy| ≤ 0.035+0.9×水平距离就并面，会把高低两层平台
    ///     跨 0.3 m 拼成一张倾斜假平面，外推出比两个平台都低的高度，人一移动/转身就往下陷；
    ///   - 只允许相邻点合并也避免斜坡被拆碎：斜坡上相邻采样高差小，会连成同一个连续坡面；
    ///   - 支撑平台按接地面积百分比滞回：
    ///       · 进入另一平台：该平台接触 ≥ 40%（5/12 = 41.7%，4/12 = 33.3% 不够），且接触份额大于当前平台（并列取更高的平台）；
    ///       · 放弃当前平台：当前平台接触 < 20%（2/12 = 16.7% 放弃；3/12 = 25% 仍保留），改取接触最多的其他平台；
    ///       · 初次接触（无历史）：取接触最多的平台（并列取更高），1~2 个孤立采样不会把整只脚带到低处；
    ///   - 用选中平台的三角形法线与采样质心拟合平面，在踝/趾位置求 GHeel / GToe（斜坡俯仰准确，边沿处可小幅外推，
    ///     外推高度限制在质心 ±0.25 m）。
    /// </summary>
    private bool QueryExactFoot(Chara c, int f, Vector3 ankle, Vector3 toe, float posY, Vector3 fallbackFwd,
                                out float heelY, out float toeY, out Vector3 normal, out int hits)
    {
        heelY = toeY = float.NaN;
        normal = Vector3.UnitY;
        hits = 0;
        var tris = groundTris.AsSpan(0, groundTriCount);
        // 平台切换的计数阈值按当前「进入占比 / 放弃占比」实时换算（默认 5/12 与 3/12）。
        var enterCount = Math.Clamp((int)(FootSamples * FootEnterShare) + 1, 1, FootSamples);
        var releaseCount = Math.Clamp((int)(FootSamples * FootReleaseShare) + 1, 0, enterCount);

        var fx = toe.X - ankle.X;
        var fz = toe.Z - ankle.Z;
        var fl = MathF.Sqrt(fx * fx + fz * fz);
        float ux, uz;
        if (fl > 0.03f) { ux = fx / fl; uz = fz / fl; }
        else
        {
            fl = 0.14f;
            var bl = MathF.Sqrt(fallbackFwd.X * fallbackFwd.X + fallbackFwd.Z * fallbackFwd.Z);
            if (bl > 1e-4f) { ux = fallbackFwd.X / bl; uz = fallbackFwd.Z / bl; }
            else { ux = 0f; uz = 1f; }
        }
        // side = cross(UnitY, fwd)
        var sx = uz;
        var sz = -ux;
        var top = posY + 0.9f;
        var bottom = posY - 2.35f;

        Span<float> sX = stackalloc float[FootSamples];
        Span<float> sZ = stackalloc float[FootSamples];
        Span<float> sY = stackalloc float[FootSamples];
        Span<Vector3> sN = stackalloc Vector3[FootSamples];
        Span<bool> sOk = stackalloc bool[FootSamples];
        Span<int> parent = stackalloc int[FootSamples];
        var baseIdx = f * FootSamples;
        for (var k = 0; k < FootSamples; k++)
        {
            var st = k / 3;
            var lt = k % 3;
            var along = fl * SampleT[st];
            var lat = SampleL[lt] * FootHalfWidth;
            var px = ankle.X + ux * along + sx * lat;
            var pz = ankle.Z + uz * along + sz * lat;
            sX[k] = px;
            sZ[k] = pz;
            parent[k] = k;
            var hit = GroundMesh.CastDown(tris, px, pz, top, bottom, out var y, out var nrm, out _);
            sOk[k] = hit;
            sY[k] = hit ? y : float.NaN;
            if (hit && float.IsFinite(nrm.X + nrm.Y + nrm.Z) && nrm.Y > 0.3f) sN[k] = nrm;
            else sN[k] = Vector3.UnitY;
            c.ExactSamples[baseIdx + k] = new Vector3(px, hit ? y : bottom, pz);
            c.ExactSampleValid[baseIdx + k] = hit;
            c.ExactSamplePicked[baseIdx + k] = false;
        }

        // 只合并足迹网格里正交相邻的采样（前后站 / 左右列），且高差在连续坡面允许范围内。
        // 这样斜坡上的 12 点会连成同一坡面，而不同高度的平台之间（哪怕只隔一个采样间距）不会跨过去合并，
        // 更不会出现旧版"任意两点按 0.035+0.9×距离"把远处两层平台并成假斜面。
        for (var i = 0; i < FootSamples; i++)
        {
            if (!sOk[i]) continue;
            var si = i / 3;
            var li = i % 3;
            for (var j = i + 1; j < FootSamples; j++)
            {
                if (!sOk[j]) continue;
                if (Math.Abs(si - j / 3) + Math.Abs(li - j % 3) != 1) continue;
                var ddx = sX[i] - sX[j];
                var ddz = sZ[i] - sZ[j];
                var dh = MathF.Sqrt(ddx * ddx + ddz * ddz);
                // 平缓/平台面：只允许很小的起伏，任何台阶都不会跨相邻点合并；
                // 斜坡面（法线明显倾斜）：按坡面高差放宽到约 49°，保证斜坡 12 点连成同一张坡面。
                var sloped = MathF.Min(sN[i].Y, sN[j].Y) < 0.985f;
                var maxDy = sloped ? 0.02f + SlopeJoinFactor * dh : 0.025f + FlatJoinFactor * dh;
                if (MathF.Abs(sY[i] - sY[j]) > maxDy) continue;
                var ri = FindRoot(parent, i);
                var rj = FindRoot(parent, j);
                if (ri != rj) parent[rj] = ri;
            }
        }

        Span<int> cRoot = stackalloc int[FootSamples];
        Span<int> cCount = stackalloc int[FootSamples];
        Span<float> cSumX = stackalloc float[FootSamples];
        Span<float> cSumY = stackalloc float[FootSamples];
        Span<float> cSumZ = stackalloc float[FootSamples];
        Span<Vector3> cNrm = stackalloc Vector3[FootSamples];
        Span<int> order = stackalloc int[FootSamples];
        var nc = 0;
        for (var i = 0; i < FootSamples; i++)
        {
            if (!sOk[i]) continue;
            var r = FindRoot(parent, i);
            var ci = -1;
            for (var k = 0; k < nc; k++)
            {
                if (cRoot[k] != r) continue;
                ci = k;
                break;
            }
            if (ci < 0)
            {
                ci = nc++;
                cRoot[ci] = r;
                cCount[ci] = 0;
                cSumX[ci] = cSumY[ci] = cSumZ[ci] = 0f;
                cNrm[ci] = Vector3.Zero;
            }
            cCount[ci]++;
            cSumX[ci] += sX[i];
            cSumY[ci] += sY[i];
            cSumZ[ci] += sZ[i];
            cNrm[ci] += sN[i];
        }
        if (nc == 0)
        {
            c.ExactHoldY[f] = float.NaN;
            c.ExactHoldFrame[f] = -100;
            c.ExactCount[f] = 0;
            c.ExactShare[f] = 0f;
            return false;
        }
        // 按平均高度从高到低排序（order[0] = 最高的平台）
        for (var i = 0; i < nc; i++) order[i] = i;
        for (var i = 0; i < nc; i++)
        for (var j = i + 1; j < nc; j++)
        {
            var yi = cSumY[order[i]] / cCount[order[i]];
            var yj = cSumY[order[j]] / cCount[order[j]];
            if (yj > yi) { var t = order[i]; order[i] = order[j]; order[j] = t; }
        }

        var prevFresh = c.ExactHoldFrame[f] >= frame - ExactHoldFrames && float.IsFinite(c.ExactHoldY[f]);
        var prev = -1;
        if (prevFresh)
        {
            var bestD = ExactHoldMatch;
            for (var k = 0; k < nc; k++)
            {
                var ci = order[k];
                var my = cSumY[ci] / cCount[ci];
                var d = MathF.Abs(my - c.ExactHoldY[f]);
                if (d < bestD) { bestD = d; prev = ci; }
            }
        }

        int pick;
        if (prev >= 0)
        {
            if (cCount[prev] >= releaseCount)
            {
                // 当前平台仍占 ≥ 25%（未低于 20% 的放弃线）：保持；
                // 只有当另一平台接触 ≥ 40% 且份额超过当前平台时才切过去（并列时取更高的平台）。
                var best = -1;
                var prevMean = cSumY[prev] / cCount[prev];
                for (var k = 0; k < nc; k++)
                {
                    var ci = order[k];
                    if (ci == prev || cCount[ci] < enterCount) continue;
                    var ciMean = cSumY[ci] / cCount[ci];
                    if (cCount[ci] < cCount[prev]) continue;
                    if (cCount[ci] == cCount[prev] && ciMean <= prevMean + 0.03f) continue;
                    if (best < 0 || cCount[ci] > cCount[best]
                        || (cCount[ci] == cCount[best] && ciMean > cSumY[best] / cCount[best]))
                        best = ci;
                }
                pick = best >= 0 ? best : prev;
            }
            else
            {
                // 当前平台接触面积 < 20%（<=2/12）：放弃，改接接触最多的其他平台；没有别的平台就暂时保留。
                var best = -1;
                for (var k = 0; k < nc; k++)
                {
                    var ci = order[k];
                    if (ci == prev) continue;
                    if (best < 0 || cCount[ci] > cCount[best]
                        || (cCount[ci] == cCount[best] && cSumY[ci] / cCount[ci] > cSumY[best] / cCount[best]))
                        best = ci;
                }
                pick = best >= 0 ? best : prev;
            }
        }
        else
        {
            // 无历史：取接触最多的平台（并列取更高），不单独偏爱最高平台的 1~2 个采样。
            var best = -1;
            for (var k = 0; k < nc; k++)
            {
                var ci = order[k];
                if (best < 0 || cCount[ci] > cCount[best]
                    || (cCount[ci] == cCount[best] && cSumY[ci] / cCount[ci] > cSumY[best] / cCount[best]))
                    best = ci;
            }
            pick = best;
        }

        var cnt = cCount[pick];
        var planeCx = cSumX[pick] / cnt;
        var planeCy = cSumY[pick] / cnt;
        var planeCz = cSumZ[pick] / cnt;
        var nn = cNrm[pick];
        var nl = nn.Length();
        nn = nl > 1e-4f ? nn / nl : Vector3.UnitY;
        if (!(nn.Y > 0.3f) || !float.IsFinite(nn.X + nn.Y + nn.Z)) nn = Vector3.UnitY;

        var holdRoot = cRoot[pick];
        for (var k = 0; k < FootSamples; k++)
        {
            if (sOk[k] && FindRoot(parent, k) == holdRoot)
                c.ExactSamplePicked[baseIdx + k] = true;
        }

        float PlaneY(float x, float z)
        {
            var y = planeCy - (nn.X * (x - planeCx) + nn.Z * (z - planeCz)) / nn.Y;
            return Math.Clamp(y, planeCy - PlaneClamp, planeCy + PlaneClamp);
        }
        heelY = PlaneY(ankle.X, ankle.Z);
        toeY = PlaneY(toe.X, toe.Z);
        if (!float.IsFinite(heelY + toeY)) return false;
        normal = nn;
        hits = cnt;
        c.ExactHoldY[f] = planeCy;
        c.ExactHoldFrame[f] = frame;
        c.ExactCount[f] = cnt;
        c.ExactShare[f] = cnt / (float)FootSamples;
        return true;
    }

    private static string RayState(Chara c, int i)
    {
        if (!c.RayDone[i]) return c.RayMisses[i] > 0 ? $"未命中×{c.RayMisses[i]}" : "无读数";
        if (c.RayMisses[i] > 0) return $"未命中×{c.RayMisses[i]}/缓存{c.RayAge[i]}帧";
        return c.RayHitLast[i] ? "命中" : $"缓存{c.RayAge[i]}帧";
    }

    private static float Horizontal(Vector3 d) => MathF.Sqrt(d.X * d.X + d.Z * d.Z);

    /// <summary>确认上一帧写进去的旋转还在（没被动画系统丢掉）—— 用来证明姿势写回真的生效了。</summary>
    private void CheckKept(Span<FFXIVClientStructs.Interop.Pointer<GameObject>> objects)
    {
        foreach (var (key, c) in chars)
        {
            if (!c.Wrote || c.WroteFrame != frame - 1) continue;
            c.Wrote = false;
            var o = c.Index < objects.Length ? objects[c.Index].Value : null;
            if (o == null || (nint)o != key || o->EntityId != c.EntityId) continue;
            if (!TryPose(o, out _, out var pose, out var map, out _) || (nint)pose != c.WrotePose || c.WroteBone >= map!.Count) continue;
            var q = Q(pose->ModelPose.Data[c.WroteBone].Rotation);
            if (MathF.Abs(Quaternion.Dot(q, c.WroteRot)) > 0.99999f) KeptOk++;
            KeptOf++;
        }
    }

    // ── 钩子内：解算并写回 ────────────────────────────────────────────────────

    private void Detour(nint a1, nint a2)
    {
        var h = hook;
        if (h == null) return;
        h.Original(a1, a2);            // 先让游戏自己采样动画，再往上叠我们的修正
        Interlocked.Increment(ref hookCalls);
        callsThisFrame++;

        // 强制测试**不经过 active**：它就是为了验证"写回这一环到底通不通"，
        // 不能反过来依赖那个可能已经坏掉的状态机。
        if (forceLeft > 0)
        {
            try
            {
                var fo = forceTargetAddr != 0 ? (GameObject*)forceTargetAddr : null;
                forceNote = fo == null ? "测试目标指针为空" : ForceBend(fo);
            }
            catch (Exception ex) { forceNote = "写回时抛异常：" + ex.GetType().Name + " " + ex.Message; }
            return;
        }

        if (!active) return;
        if (Environment.CurrentManagedThreadId != frameThread) OffThread = true;
        try
        {
            lock (gate) { if (active) SolveAll(); }
        }
        catch (Exception ex) { Fail(ex); }
    }

    private void SolveAll()
    {
        var mgr = GameObjectManager.Instance();
        if (mgr == null) return;
        var objects = mgr->Objects.IndexSorted;
        var dt = solvedFrame == frame ? 0f : frameDt;
        solvedFrame = frame;

        if (forceLeft > 0 && player != null)
        {
            forceNote = ForceBend(player);
            return;
        }

        foreach (var (key, c) in chars)
        {
            var o = c.Index < objects.Length ? objects[c.Index].Value : null;
            if (o == null || (nint)o != key || o->EntityId != c.EntityId) continue;
            if (!c.Eligible && c.Plan.W <= 0f && c.Plan.Drop == 0f &&
                c.Path.Weight <= 0f && c.Stance[0].Weight <= 0f && c.Stance[1].Weight <= 0f)
            {
                ResetSolve(c);
                c.VisualDrop = 0f;
                continue;
            }
            SolveCalls++;
            Solve(o, c, dt);
            if (o == player)
            {
                LastDrawOffset = o->DrawOffset.Y;
                LastVisualHave = MathF.Abs(c.VisualDrop) > 1e-4f;
            }
        }
    }

    /// <summary>
    /// 强制把左腿抬起 12 cm 并保持约 3 秒。
    ///
    /// 存在的理由：正常 IK 只在"脚下地面和角色根部地面不一样高"时才动手，
    /// 站在平地上它**本来就应该一动不动**。所以"看起来没生效"可能不是 bug。
    /// 这个测试绕开所有判定（包括 active），自己确保钩子在位，直接走同一条写回路径。
    /// 3 秒后会自己把结果打到聊天框，不需要另外查。
    /// </summary>
    public string ForceTestAt(nint address)
    {
        if (address == 0) return "没有角色（先登入）";
        forceTargetAddr = address;
        forceLeft = 180;
        forceNote = null;
        forceBaseA = null;
        forceReportPending = true;

        if (!EnsureHook())
            return $"钩子没装上：{Status}。强制测试没法进行。";

        return $"钩子在位（RVA 0x{Rva(hookedAt):X}），已开始强制抬腿 3 秒。到时间会把结果打在聊天框。";
    }

    private static long Rva(nint at)
    {
        if (at == 0) return 0;
        try
        {
            using var p = System.Diagnostics.Process.GetCurrentProcess();
            var m = p.MainModule;
            return m != null ? at - (nint)m.BaseAddress : at;
        }
        catch { return at; }
    }

    private void FlushForceReport()
    {
        if (!forceReportPending) return;
        forceReportPending = false;
        var msg = forceNote != null
            ? "强制测试：" + forceNote
            : "强制测试失败：钩子在 3 秒内一次都没被调用"
              + (hook == null ? $"（钩子未建立：{Status}）" : "（钩子建立在这条函数上，但游戏从没走过它 —— 特征码指错了函数）");
        try
        {
            Plugin.Print("[测试] " + msg);
            Plugin.Print("[漏斗] " + Funnel());
        }
        catch { }
    }

    /// <summary>上一帧强制测试的结果（ForceTest 之后读）。</summary>
    public string ForceReport => forceNote ?? "";

    private string ForceBend(GameObject* o)
    {
        if (!TryPose(o, out _, out var pose, out var map, out _))
            return "取不到骨架/骨映射（模型类型不是 Human，或找不到 j_asi_a/b/d/e 四根腿骨）";
        var model = pose->GetSyncedPoseModelSpace();
        if (model == null || model->Data == null || model->Length < map!.Count) return "取不到模型空间姿势";

        var H = V(model->Data[map.Thigh[0]].Translation);
        var K = V(model->Data[map.Knee[0]].Translation);
        var A = V(model->Data[map.Foot[0]].Translation);

        // 目标用**绝对位置**，每帧朝同一个点收敛 —— 否则逐帧叠加会把腿一路抬到天上
        forceBaseA ??= A;
        var baseA = forceBaseA.Value;

        // 两个方向都解一次（先不写回），挑"能到达"的那个。
        // 顺带就把模型空间的 Y 朝向测出来了：抬起脚到底是 +Y 还是 -Y。
        var up = baseA + new Vector3(0f, 0.12f, 0f);
        var dn = baseA + new Vector3(0f, -0.12f, 0f);
        var okUp = LegIk.Solve(H, K, A, up, map.Forward, out var q1u, out var q2u, out _, out var cu, false) && !cu;
        var okDn = LegIk.Solve(H, K, A, dn, map.Forward, out var q1d, out var q2d, out _, out var cd, false) && !cd;

        Quaternion q1, q2;
        Vector3 target;
        string dir;
        if (okUp) { q1 = q1u; q2 = q2u; target = up; dir = "+Y"; }
        else if (okDn) { q1 = q1d; q2 = q2d; target = dn; dir = "-Y"; }
        else
        {
            return $"两个方向都超出可达范围（+Y 被钳 {cu}，-Y 被钳 {cd}）｜"
                   + $"腿长 {map.LegLength:0.###}｜髋膝踝距离 {Vector3.Distance(H, K):0.###}/{Vector3.Distance(K, A):0.###}/"
                   + $"{Vector3.Distance(H, A):0.###} —— 当前姿势本身就不像站立";
        }

        var th = pose->AccessBoneModelSpace(map.Thigh[0], hkaPose.PropagateOrNot.Propagate);
        if (th == null) return "AccessBoneModelSpace(大腿) 返回空";
        var beforeThigh = Q(th->Rotation);
        SetRot(th, q1 * beforeThigh);

        var kn = pose->AccessBoneModelSpace(map.Knee[0], hkaPose.PropagateOrNot.Propagate);
        if (kn != null) SetRot(kn, q2 * Q(kn->Rotation));

        pose->GetSyncedPoseLocalSpace();
        var after = pose->GetSyncedPoseModelSpace();
        var got = after != null && after->Data != null ? Q(after->Data[map.Thigh[0]].Rotation) : beforeThigh;
        var endA = after != null && after->Data != null ? V(after->Data[map.Foot[0]].Translation) : A;

        var moved = QuatDeg(beforeThigh, got);
        var travelled = (endA - baseA).Length();
        return $"大腿转 {moved:0.0}°，踝相对基准移动 {travelled * 1000f:0} mm，方向 {dir}，"
               + $"目标点残差 {(endA - target).Length() * 1000f:0} mm｜腿长 {map.LegLength:0.###}"
               + $"（髋→膝 {Vector3.Distance(H, K):0.###} / 膝→踝 {Vector3.Distance(K, A):0.###}）"
               + $"｜骨号 髋#{map.Thigh[0]} 膝#{map.Knee[0]} 踝#{map.Foot[0]} 趾#{map.Toe[0]}";
    }

    private static float QuatDeg(Quaternion a, Quaternion b)
    {
        var d = MathF.Abs(Quaternion.Dot(a, b));
        return 2f * MathF.Acos(Math.Clamp(d, 0f, 1f)) * 180f / MathF.PI;
    }

    /// <summary>漏斗的短版，给屏幕状态牌用。</summary>
    public string FunnelShort
        => "帧" + FrameCalls + "/骨架" + PoseOk + "/可接管" + EligibleSeen + "/解算" + SolveCalls
           + "/权重" + PlanActive + "/修正" + ShiftSignificant + "/写入" + WroteBones;

    /// <summary>七道闸门的漏斗，一条就能看出卡在哪。</summary>
    public string Funnel()
        => $"①帧 {FrameCalls} → ②骨架 {PoseOk} → ③可接管 {EligibleSeen} → ④解算 {SolveCalls} → " +
           $"⑤权重>0 {PlanActive} → ⑥修正量够大 {ShiftSignificant} → ⑦写骨头 {WroteBones}" +
           (forceLeft > 0 ? $"｜强制测试中：{forceNote ?? "…"}" : "") +
           (Hooked && FrameCalls == 0
               ? "｜⚠ 钩子一次都没被调用：这条函数没在调用链上，试 /slk addr 0xD486A（0.7.x 用过、实测会走到）"
               : "");

    /// <summary>
    /// 上一帧的活数值。这是判断「IK 到底该不该动」的唯一依据：
    /// 根地面 == 双脚地面时，<c>raise</c> 恒等于 0，修正量就恒等于 0 —— 那不是失效，是本来的设计。
    /// </summary>
    public string Live()
    {
        static string M(float v, float scale) => float.IsFinite(v) ? (v * scale).ToString("0") : "无";
        var rootDelta = float.IsFinite(LastGRoot) && float.IsFinite(LastPosY) ? M(LastGRoot - LastPosY, 1000f) : "无";
        return "玩家地面 根" + M(LastGRoot, 1000f) + "（规划 " + M(LastEffectiveRoot, 1000f) + "）"
               + "｜左跟" + M(LastGHeelL, 1000f) + " 左趾" + M(LastGToeL, 1000f)
               + "｜右跟" + M(LastGHeelR, 1000f) + " 右趾" + M(LastGToeR, 1000f) + " mm"
               + "｜根-pos.Y " + rootDelta + " mm"
               + "\n状态 帧" + LastPlayerFrame + "｜Mode=" + LastMode
               + "｜Jump=" + LastJumping + "｜空中=" + LastAirborne + "｜自检=" + (LastProbe ? "本帧" : "每" + ProbeIntervalFrames + "帧")
               + "｜Eligible=" + LastEligible + "｜HaveRays=" + LastHaveRays
               + "｜根兜底=" + LastRootFallback + "｜支撑脚=" + (LastSupportPinned < 0 ? "无" : LastSupportPinned == 0 ? "左" : "右")
               + "｜踝高比 " + (float.IsFinite(LastUpL) ? LastUpL.ToString("0.000") : "无")
               + "｜权重 " + LastW.ToString("0.00")
               + "｜修正 左" + M(LastShiftL, 1000f) + " 右" + M(LastShiftR, 1000f) + " mm"
               + "｜够脚 左" + (LastReachClampL ? "差" + M(LastReachGapL, 1000f) + " mm" : "够")
               + " 右" + (LastReachClampR ? "差" + M(LastReachGapR, 1000f) + " mm" : "够")
               + "｜下压 " + M(LastDrop, 1000f) + " mm（目标 " + M(LastDropTarget, 1000f) + "）"
               + "\n骨盆姿势下沉 " + M(LastDrop, 1000f) + " mm（写入 waist 局部平移，同帧补偿踝目标）"
               + "｜DrawOffset " + M(LastDrawOffset, 1000f)
               + "\n台阶路径 " + (StairsOn
                    ? $"X {M(LastStair, 1000f)} mm｜飞越权重 {LastFlight:0.00}｜坡度 {LastGrade:0.00}｜骨盆 {M(LastPelvis, 1000f)} mm｜grounded {LastGrounded:0.00}"
                    : "关")
               + "｜脚垫 左" + M(LastPadL, 1000f) + " 右" + M(LastPadR, 1000f) + " mm"
               + "｜钉踏面 左" + (LastPinnedL ? "是" : "否") + " 右" + (LastPinnedR ? "是" : "否")
               + "｜踏面钉住 " + LastStepPlants + " 次｜踏面预测 " + LastStepPredictions + " 次"
               + "\n模型地面 " + (StairsOn && StairModels
                   ? (LastWorldStatus + "｜附近部件 " + LastWorldParts + "｜已烘踏面块 " + LastWorldPieces + "｜待读 " + LastWorldWaiting + "｜本帧模型替换碰撞 " + LastWorldUses + " 次")
                   : "关（只用碰撞射线 = 楼梯会被当斜坡）")
               + "｜融合读数 左跟" + M(LastTreadHeelL, 1000f) + " 左趾" + M(LastTreadToeL, 1000f)
               + " 右跟" + M(LastTreadHeelR, 1000f) + " 右趾" + M(LastTreadToeR, 1000f) + " mm"
               + "（来源 左跟" + ((LastSrcBits & 1) != 0 ? "模型" : "碰撞") + " 左趾" + ((LastSrcBits & 2) != 0 ? "模型" : "碰撞")
               + " 右跟" + ((LastSrcBits & 4) != 0 ? "模型" : "碰撞") + " 右趾" + ((LastSrcBits & 8) != 0 ? "模型" : "碰撞") + "）"
               + "\n精确网格 " + (LastMeshValid
                    ? $"True｜三角 {LastMeshTris}｜刷新 {LastMeshMs:0.00} ms｜缓存 {LastMeshAge} 帧｜序号 {LastMeshSeq}"
                    : "False（回退射线）")
               + "｜精确脚 左" + (LastExactUsed ? (LastExactFootL ? $"精确({LastExactHitsL}/12={LastExactHitsL * 100 / FootSamples}%)" : "无接触") : "未用")
               + " 右" + (LastExactUsed ? (LastExactFootR ? $"精确({LastExactHitsR}/12={LastExactHitsR * 100 / FootSamples}%)" : "无接触") : "未用")
               + "\n下沉规范 " + LastDropSpec
               + "\n射线 " + LastRayInfo
               + (DebugLift != 0f ? "｜【模拟】左脚地面 +" + M(DebugLift, 1000f) + " mm" : "");
    }


    private static void ResetSolve(Chara c)
    {
        c.Corr[0] = c.Corr[1] = 0f;
        c.CorrV[0] = c.CorrV[1] = 0f;
        c.Easing = false;
        c.EditCount = 0;
        for (var i = 0; i < 10; i++) c.Residual[i] = Quaternion.Identity;
        c.Path.Reset();
        c.Stance[0].Reset();
        c.Stance[1].Reset();
        c.Gait.Reset();
        c.Pelvis = c.PelvisV = 0f;
        c.HaveFused[0] = c.HaveFused[1] = false;
        c.ModelBits = 0;
        c.ModelHold[0] = c.ModelHold[1] = 0f;
        c.ModelHoldY[0] = c.ModelHoldY[1] = float.NaN;
        c.ModelHoldG[0] = c.ModelHoldG[1] = float.NaN;
        c.GroundedS = 1f;
        c.HaveGrounded = false;
        for (var f = 0; f < 2; f++) { c.RawAt[f] = 0; c.RawCount[f] = 0; }
    }

    private static void EditPut(Chara c, int bone, Quaternion rot, bool move = false, Vector3 trans = default)
    {
        if (bone < 1) return;
        for (var k = 0; k < c.EditCount; k++)
        {
            if (c.EditBone[k] != bone) continue;
            c.EditRot[k] = rot;
            if (move) { c.EditMove[k] = true; c.EditTrans[k] = trans; }
            return;
        }
        if (c.EditCount >= c.EditBone.Length) return;
        var n = c.EditCount++;
        c.EditBone[n] = bone;
        c.EditRot[n] = rot;
        c.EditMove[n] = move;
        c.EditTrans[n] = trans;
    }

    private static bool EditFind(Chara c, int bone, out int at)
    {
        for (var k = 0; k < c.EditCount; k++)
        {
            if (c.EditBone[k] != bone) continue;
            at = k;
            return true;
        }
        at = -1;
        return false;
    }

    private static void SetBasis(Chara c, hkQsTransformf* lp, int slot, int bone)
    {
        c.BasisBone[slot] = bone >= 1 ? bone : -1;
        c.BasisRot[slot] = bone >= 1 ? Q(lp[bone].Rotation) : Quaternion.Identity;
    }

    /// <summary>Convert a cumulative model-space rotation into the joint's local rotation (Kinesis TerrainRig.Turn).</summary>
    private static void TurnEdit(Chara c, BoneMap map, hkQsTransformf* mp, int slot, int bone, Quaternion cumulative, Quaternion delta)
    {
        if (bone < 1 || slot < 0 || slot >= 10) return;
        var parents = map.Parents;
        if (parents.Length != map.Count || bone >= parents.Length) return;
        var par = parents[bone];
        if (par < 0 || par >= map.Count) return;
        var parentR = Q(mp[par].Rotation);
        var modelR = Q(mp[bone].Rotation);
        var local = Quaternion.Normalize(Quaternion.Conjugate(cumulative * parentR) * delta * modelR);
        EditPut(c, bone, local);
    }

    /// <summary>Limit only the IK residual in the joint's own frame; authored animation angular velocity passes through.</summary>
    private void EaseCorrections(Chara c, float dt, float mv)
    {
        if (!c.Easing && mv < 0.3f && c.Path.Weight <= 0f) return;
        var pending = false;
        for (var f = 0; f < 2; f++)
        {
            for (var i = 0; i < 5; i++)
            {
                var slot = f * 5 + i;
                var j = c.BasisBone[slot];
                if (j < 1) continue;
                var basis = c.BasisRot[slot];
                var has = EditFind(c, j, out var at);
                var goal = has ? Quaternion.Normalize(Quaternion.Conjugate(basis) * c.EditRot[at]) : Quaternion.Identity;
                ref var old = ref c.Residual[slot];
                if (!c.Easing) old = Quaternion.Identity;
                var dot = Math.Clamp(MathF.Abs(Quaternion.Dot(old, goal)), 0f, 1f);
                var radians = dot < 0.999999f ? 2f * MathF.Acos(dot) : 0f;
                var max = (i == 1 ? ResidualKnee : i == 0 ? ResidualThigh : ResidualFoot) * dt;
                if (radians > max)
                {
                    goal = Quaternion.Normalize(Quaternion.Slerp(old, goal, max / radians));
                    var nb = Quaternion.Normalize(basis * goal);
                    if (has) c.EditRot[at] = nb;
                    else EditPut(c, j, nb);
                    pending = true;
                }
                old = goal;
            }
        }
        c.Easing = pending || mv >= 0.3f || c.Path.Weight > 0f;
    }
    private void Solve(GameObject* o, Chara c, float dt)
    {
        c.EditCount = 0;
        if (!TryPose(o, out var skel, out var pose, out var map, out _))
        {
            c.Plan.Reset();
            ResetSolve(c);
            c.VisualDrop = 0f;
            return;
        }
        var t = skel->Transform;
        var sy = t.Scale.Y;
        if (!(sy > 0.05f && sy < 20f)) return;

        // Sync both local and model pose first; write back through local pose channels once per bone.
        var local = pose->GetSyncedPoseLocalSpace();
        var model = pose->GetSyncedPoseModelSpace();
        if (local == null || local->Data == null || local->Length < map!.Count) { c.Plan.Reset(); ResetSolve(c); return; }
        if (model == null || model->Data == null || model->Length < map.Count) return;
        var lp = local->Data;
        var mp = model->Data;

        Span<Vector3> H = stackalloc Vector3[2], K = stackalloc Vector3[2], A = stackalloc Vector3[2], Tt = stackalloc Vector3[2];
        for (var f = 0; f < 2; f++)
        {
            H[f] = V(mp[map.Thigh[f]].Translation);
            K[f] = V(mp[map.Knee[f]].Translation);
            A[f] = V(mp[map.Foot[f]].Translation);
            Tt[f] = V(mp[map.Toe[f]].Translation);
            if (!float.IsFinite(H[f].X + H[f].Y + H[f].Z + K[f].X + K[f].Y + K[f].Z
                             + A[f].X + A[f].Y + A[f].Z + Tt[f].X + Tt[f].Y + Tt[f].Z)) return;
        }

        // Capture original local rotations (basis for Turn and residual easing).
        for (var f = 0; f < 2; f++)
        {
            var slot = f * 5;
            SetBasis(c, lp, slot + 0, map.Thigh[f]);
            SetBasis(c, lp, slot + 1, map.Knee[f]);
            SetBasis(c, lp, slot + 2, map.Foot[f]);
            SetBasis(c, lp, slot + 3, map.SkirtF[f]);
            SetBasis(c, lp, slot + 4, map.SkirtS[f]);
        }

        var legW = map.LegLength * sy;
        Span<FootPlan.Foot> feetIn = stackalloc FootPlan.Foot[2];
        Span<Vector3> awS = stackalloc Vector3[2], twS = stackalloc Vector3[2], hwS = stackalloc Vector3[2];
        Span<float> padS = stackalloc float[2], padGroundS = stackalloc float[2];
        var mv = MathF.Max(c.Moving, c.Turning);
        // 站定（水平速度很低）：读数走中值滤波 + 模型粘滞；走起来直接跟，避免拖慢上台阶。
        var calm = c.Speed < 0.35f;
        var pos = N(o->Position);
        var external = o->DrawOffset.Y;
        if (o == player) { worldUses = 0; LastWorldUses = 0; }

        // ── 双源地面仲裁（旧层：缓存射线 + 精确碰撞网格平面；新层：WorldGround 模型踏面 + Kinesis 台阶层）──
        // 两端（脚跟/脚趾）各自向两层取高度：
        //   · 旧层值 = c.Ground（精确网格同平面外推，或缓存射线去离群后的读数）—— 平地/斜坡/平台边缘的支撑面最准；
        //   · 新层值 = probe.Sample（碰撞射线 + WorldGround 模型踏面替换）—— 楼梯上只有模型里才有真踏面。
        // 仲裁：agree 在平地上 2 cm（模型与碰撞差一点就不动，保留旧层结果），上坡/上台阶压到 0：
        //   模型与碰撞差 > agree → 该端用模型（真踏面）；否则用旧层。
        // 同一只脚只认一个来源：一端拿到真踏面、另一端模型没有面（还是旧层的斜面外推）时跟随这一端，
        //   避免「半边踏面 + 半边假斜坡」把脚拼成斜的。
        var grade = MathF.Abs(c.Grad.Length());
        var agree = 0.02f * (1f - LegIk.SmoothStep(0.03f, 0.08f, grade));
        var modelOn = StairsOn && StairModels && world != null;
        var srcBits = 0;
        for (var f = 0; f < 2; f++)
        {
            var aw = ToWorld(skel, A[f]);
            var tw = ToWorld(skel, Tt[f]);
            var hw = ToWorld(skel, H[f]);
            awS[f] = aw; twS[f] = tw; hwS[f] = hw;

            var prevOk = dt > 0f && c.FootWFrame == frame - 1 && float.IsFinite(c.FootW[f].X);
            if (dt > 0f)
            {
                c.FootSpeed[f] = prevOk ? Horizontal(aw - c.FootW[f]) / dt : float.NaN;
                if (f == 1) c.FootWFrame = frame;
                c.FootW[f] = aw;
            }

            // 旧层：精确网格平面（ExactFootOk）或缓存射线。
            var colHeel = c.Ground[1 + f * 2];
            var colToe = c.Ground[2 + f * 2];
            var colNrm = c.Normal[1 + f * 2];
            // 脚垫（动画抬脚量）只用旧层碰撞地面量：动画是照着碰撞地面编的，脚踩实时脚踝≈碰撞地面+站立踝高 → 脚垫≈0；
            // 模型踏面只决定「脚应该放在哪」，不参与抬脚判定 —— 否则踏面比斜坡高一截时会把踩实误判成抬脚、低一截时又会把抬脚吞掉。
            var animGround = float.IsFinite(colHeel) ? colHeel : c.RootGround;
            padS[f] = float.IsFinite(animGround) && float.IsFinite(aw.Y)
                ? MathF.Max(0f, aw.Y - (animGround + map.StandAnkle * sy)) : float.NaN;
            // 给 grounded 用的「动画自身抬脚量」：相对根平面量，不掺地形。Kinesis 的 grounded 取自动作混合器的脚垫高度；
            // 用碰撞地面量在斜坡上会失真：上坡时后脚相对根平面被斜坡垫高，站着的脚也被当成抬起 → grounded 掉到 0，
            // 每一步有一半时间修正被收回（看起来就是「上坡移动时 IK 没正确生效」）。
            padGroundS[f] = float.IsFinite(pos.Y) && float.IsFinite(aw.Y)
                ? MathF.Max(0f, aw.Y - (pos.Y + map.StandAnkle * sy)) : float.NaN;
            // 旧层否决新层：精确网格判定这只脚 12 个足迹采样全无接触（脚下确实没有东西）→ 至少按「已抬起」处理，
            // 步态时钟不会误判落地，StairFoot 也不会把它钉在踏面上。
            if (c.ExactUsed && !c.ExactFootOk[f] && float.IsFinite(padS[f]))
                padS[f] = MathF.Max(padS[f], StairTune.LiftPad);

            var gh = colHeel;
            var gt = colToe;
            var nrm = colNrm;
            var heelModel = false;
            var toeModel = false;
            var heldFoot = false;
            var slopeOk = false;
            var prevBits = 0;
            // 新层：与 Kinesis TerrainPose.Apply 的 heel/toe 采样一致 probe.Sample(1+f*2, 踝, …) / (2+f*2, 趾, …)。
            if (modelOn)
            {
                prevBits = c.ModelBits & (3 << (f * 2));
                var hh = probe.Sample(1 + f * 2, aw, pos.Y, agree);
                heelModel = probe.Replaced && float.IsFinite(hh.Height);
                var tt = probe.Sample(2 + f * 2, tw, pos.Y, agree);
                toeModel = probe.Replaced && float.IsFinite(tt.Height);
                // 粘滞：上一帧这一端用的是模型踏面，这一帧碰撞与模型只差一点（≤ agree，没触发替换）→ 继续用模型，
                // 不在「碰撞 ↔ 模型」之间逐帧来回翻（每翻一次脚就跳 2 cm，膝盖跟着抽一下）。
                if (!heelModel && (prevBits & (1 << (f * 2))) != 0 && float.IsFinite(colHeel)
                    && probe.ModelAt(aw.X, aw.Z, colHeel, out var mh, out var mn) && MathF.Abs(mh - colHeel) <= 0.08f)
                {
                    heelModel = true; hh = new TerrainHit(mh, mn);
                }
                if (!toeModel && (prevBits & (2 << (f * 2))) != 0 && float.IsFinite(colToe)
                    && probe.ModelAt(tw.X, tw.Z, colToe, out var mt, out var mn2) && MathF.Abs(mt - colToe) <= 0.08f)
                {
                    toeModel = true; tt = new TerrainHit(mt, mn2);
                }
                if (heelModel) { gh = hh.Height; nrm = hh.Normal; }
                if (toeModel) { gt = tt.Height; if (!heelModel) nrm = tt.Normal; }
                // 站定时模型踏面短暂不可用（块在重建 / 附近部件未读完把整片答案挡住 / 脚下圆区还没读完）：
                // 先保持上一帧读数一会儿（最长 2.5 s），不要掉回碰撞平面又跳回来 —— 站在绳索圈里那种
                // 「左腿每隔几秒完全升起再沉下去」就是这里掉回碰撞平面造成的。身体高度变了（升降台/传送）就立刻放弃保持。
                if (calm && prevBits != 0 && !heelModel && !toeModel && c.HaveFused[f] && float.IsFinite(c.FusedHeel[f]))
                {
                    if (c.ModelHold[f] <= 0f || !float.IsFinite(c.ModelHoldY[f]))
                    {
                        c.ModelHoldY[f] = pos.Y; c.ModelHoldG[f] = c.RootGround; c.ModelHoldXZ[f] = new Vector2(pos.X, pos.Z);
                    }
                    // 站着不动、脚下根地面和身体高度都没变：模型层只是暂时读不到/被挡，就一直保持上一帧读数，
                    // 不回到碰撞平面（否则站在绳索圈里左腿会每隔几秒升起再沉下去）。
                    // 身体高度、根地面或水平位置变了（升降台、传送、被推动）就立刻放弃保持。
                    var movedXZ = Vector2.Distance(c.ModelHoldXZ[f], new Vector2(pos.X, pos.Z));
                    var groundMoved = !float.IsFinite(c.RootGround) || MathF.Abs(c.RootGround - c.ModelHoldG[f]) > 0.06f;
                    if (MathF.Abs(pos.Y - c.ModelHoldY[f]) > 0.06f || groundMoved || movedXZ > 0.15f) c.ModelHold[f] = 100f;
                    else c.ModelHold[f] = MathF.Min(c.ModelHold[f] + dt, 50f);
                    if (c.ModelHold[f] < 100f) heldFoot = true;
                }
                if (heelModel || toeModel) { c.ModelHold[f] = 0f; c.ModelHoldY[f] = float.NaN; c.ModelHoldG[f] = float.NaN; }
            }
            else c.ModelHold[f] = 0f;

            var modelUsed = heelModel || toeModel;
            var span = Horizontal(tw - aw);
            if (heldFoot)
            {
                // 模型暂时不可用：沿用上一帧融合读数，不参与下面的仲裁/滤波。
                modelUsed = false;
                srcBits |= prevBits;
            }
            else if (modelUsed)
            {
                // 只有一端拿到模型高度时，用模型法线沿脚掌方向外推另一端（保持同一坡面），不要拍平成水平。
                var dirH = tw - aw; dirH.Y = 0f;
                var spanLen = dirH.Length();
                var riseAlong = spanLen > 1e-4f ? LegIk.SideRise(nrm, dirH / spanLen) * spanLen : 0f;
                if (!float.IsFinite(riseAlong)) riseAlong = 0f;
                if (!heelModel && float.IsFinite(gt)) gh = gt - riseAlong;
                if (!toeModel && float.IsFinite(gh)) gt = gh + riseAlong;
                if (!float.IsFinite(gh)) gh = gt;
                if (!float.IsFinite(gt)) gt = gh;
                // 同一张坡面：两端高差与法线坡度一致（而不是横跨两级踏面）→ 允许按真实坡度俯仰（同精确网格，上限 43°）；
                // 跨踏面则留给 FootPlan 的「趾高出一截 → 整只脚抬到高踏面、俯仰归零」。
                if (float.IsFinite(gh) && float.IsFinite(gt) && spanLen > 0.04f)
                    slopeOk = MathF.Abs((gt - gh) - riseAlong) <= MathF.Max(0.012f, 0.12f * spanLen);
            }
            if (!heldFoot)
            {
                if (LowGround && c.RootFallback && f == c.SupportPinned)
                {
                    gh = c.RootGround;
                    gt = c.RootGround;
                    modelUsed = heelModel = toeModel = false;
                    slopeOk = false;
                }
                if (f == 0 && DebugLift != 0f && float.IsFinite(gh)) gh += DebugLift;
                if (heelModel) srcBits |= 1 << (f * 2);
                if (toeModel) srcBits |= 2 << (f * 2);
            }

            // 站定防抖：原始读数（不论来自哪一层）在站定时先过 5 帧中值滤波 —— 模型块重建、精确网格换簇、
            // 射线擦边造成的 1~2 帧尖峰直接被吃掉；滤波后的目标按 0.75 m/s 滑过去（12 cm 约 0.16 s 到位，
            // 不再像旧版 0.30 m/s 那样肉眼可见地「慢慢从模型里升起来」）。走起来（不 calm）绕过滤波直接跟。
            if (heldFoot)
            {
                gh = c.FusedHeel[f]; gt = c.FusedToe[f];
            }
            else if (!c.HaveFused[f])
            {
                c.FusedHeel[f] = gh; c.FusedToe[f] = gt; c.HaveFused[f] = true;
                SeedRaw(c, f, gh, gt);
            }
            else if (calm && dt > 0f)
            {
                if (float.IsFinite(gh) && float.IsFinite(gt))
                {
                    var off = f * Chara.FuseWindow;
                    c.RawAt[f] = (c.RawAt[f] + 1) % Chara.FuseWindow;
                    c.RawHeel[off + c.RawAt[f]] = gh; c.RawToe[off + c.RawAt[f]] = gt;
                    if (c.RawCount[f] < Chara.FuseWindow) c.RawCount[f]++;
                }
                if (c.RawCount[f] >= Chara.FuseWindow)
                {
                    var mh2 = Median5(c.RawHeel, f * Chara.FuseWindow);
                    var mt2 = Median5(c.RawToe, f * Chara.FuseWindow);
                    var slew = (0.75f + 11.25f * LegIk.SmoothStep(0.05f, 0.25f, mv)) * dt;
                    gh = float.IsFinite(mh2) && float.IsFinite(c.FusedHeel[f]) ? MoveTowards(c.FusedHeel[f], mh2, slew) : c.FusedHeel[f];
                    gt = float.IsFinite(mt2) && float.IsFinite(c.FusedToe[f]) ? MoveTowards(c.FusedToe[f], mt2, slew) : c.FusedToe[f];
                }
                else
                {
                    gh = c.FusedHeel[f]; gt = c.FusedToe[f];
                }
                if (float.IsFinite(gh)) c.FusedHeel[f] = gh;
                if (float.IsFinite(gt)) c.FusedToe[f] = gt;
            }
            else
            {
                // 走起来：滑窗用最新读数重置，直接跟随。
                SeedRaw(c, f, gh, gt);
                if (float.IsFinite(gh)) c.FusedHeel[f] = gh;
                if (float.IsFinite(gt)) c.FusedToe[f] = gt;
                gh = float.IsFinite(gh) ? c.FusedHeel[f] : float.NaN;
                gt = float.IsFinite(gt) ? c.FusedToe[f] : float.NaN;
            }
            if (!float.IsFinite(gh) || !float.IsFinite(gt)) c.HaveFused[f] = false;

            var l1 = Vector3.Distance(H[f], K[f]) * sy;
            var l2 = Vector3.Distance(K[f], A[f]) * sy;

            feetIn[f] = new FootPlan.Foot
            {
                Valid = c.HaveRays && float.IsFinite(gh),
                GHeel = gh,
                GToe = gt,
                Span = span,
                Up = (A[f].Y - map.StandAnkle) / map.LegLength,
                Speed = c.FootSpeed[f],
                HipDy = hw.Y - aw.Y,
                HipDh = Horizontal(aw - hw),
                LegLen = l1 + l2,
                MinReach = MathF.Abs(l1 - l2),
                Side = RollStrength > 0f ? SideOf(nrm, tw - aw) : 0f,
                NormalY = float.IsFinite(nrm.Y) && nrm.Y > 0.001f ? nrm.Y : 1f,
                // 模型踏面不是同一张平面（脚可能横跨两级踏面）：交给 Kinesis FootPlan.Ground 的
                // 「趾高出一大截 → 整只脚抬到高踏面、俯仰归零」规则；两端都来自旧层且精确脚有效时才用精确斜面俯仰。
                Exact = !heldFoot && ((c.ExactUsed && c.ExactFootOk[f] && !modelUsed) || (modelUsed && slopeOk)),
                // 这只脚的踏面来自可视模型层（含站定保持的模型读数）：FootPlan 站定沉身要用。
                Model = (srcBits & (3 << (f * 2))) != 0,
            };
        }

        c.ModelBits = srcBits;

        // ── Kinesis 台阶路径（StepState）：把 Position.Y 的逐级跳变拟合成平滑爬升/飞越偏移 stair ──
        var eligible = c.Eligible && c.HaveRays;
        // Kinesis 的 gait.Near 是「未来 0.12 s 的水平位移」（speed × 0.12），不是速度；StairFoot 里会再 /0.12 还原成速度。
        var gait = c.Gait.Update(padS[0], padS[1], c.Vel * 0.12f, c.Speed, walking, mv, dt);
        // grounded 用相对根平面的动画抬脚量（见上），且不含 ExactFootOk 强制抬脚那一下：精确网格换簇时脚垫不会被瞬间顶到
        // LiftPad，修正量不会跟着掉一截；再经 40 ms 低通，阈值附近抖动也不会让膝盖一抽一抽。
        var padGMin = float.IsFinite(padGroundS[0]) && float.IsFinite(padGroundS[1]) ? MathF.Min(padGroundS[0], padGroundS[1]) : float.NaN;
        var groundedRaw = float.IsFinite(padGMin) ? 1f - LegIk.SmoothStep(StairTune.GroundLo, StairTune.GroundHi, padGMin) : 1f;
        if (dt > 0f)
        {
            if (!c.HaveGrounded) { c.GroundedS = groundedRaw; c.HaveGrounded = true; }
            else c.GroundedS += (groundedRaw - c.GroundedS) * StairMath.Damp(dt, 0.04f);
        }
        var grounded = c.GroundedS;
        var stairOpt = new TerrainOptions
        {
            Ik = eligible,
            Walk = walking,
            Stairs = StairsOn && eligible,
            MaxStep = StairTune.MaxStep,
            Settle = StairTune.Settle,
        };
        // StepState 内部有 grade*dx/dt，dt=0（同一帧第二次回调）时跳过路径更新，避免除零。
        var stair = StairsOn && dt > 0f ? c.Path.Update(pos, external, dt, stairOpt, probe, gait) : 0f;
        if (!float.IsFinite(stair)) stair = 0f;

        var inp = new FootPlan.Input
        {
            Eligible = eligible,
            SpeedWeight = c.SpeedWeight,
            Moving = mv,
            InPlace = c.Moving < 0.15f,
            GRoot = c.RootGround,
            RootGrounded = !c.RootFallback,
            GRootSeen = RootSeen ? c.GroundSeen : float.NaN,
            Roll = RollStrength,
            // 台阶路径偏移交给 FootPlan 一起扣掉（拆出台阶平滑后这里曾恒为 0）。
            X = stair,
            Applied = stair,
            MaxLift = MaxLiftFactor * legW,
            MaxDrop = MaxDropFactor * legW,
            Dt = dt,
            L = feetIn[0],
            R = feetIn[1],
        };
        c.Plan.Response = Response;
        c.Plan.LowGround = LowGround;
        c.Plan.LowReachTime = LowReachTime;
        c.Plan.Tune = planTuning;
        c.Plan.Update(inp, out var plan);

        // ── Kinesis TerrainPose 组合段 ──
        // Shift = 台阶路径偏移 + 爬坡骨盆下沉(弹簧) + Drop × grounded × (1 - 台阶飞越权重)
        var flight = StairsOn ? c.Path.Weight : 0f;
        var clearance = eligible && walking ? -StairTune.PelvisClear * legW * Math.Clamp(MathF.Abs(c.Path.Slope) * 2f, 0f, 1f) : 0f;
        LegIk.Spring(ref c.Pelvis, ref c.PelvisV, clearance * flight, 4.74f / MathF.Max(StairTune.PelvisTime, 0.02f), dt);
        var poseShift = stair + c.Pelvis + (float.IsFinite(c.Plan.Drop) ? c.Plan.Drop : 0f) * grounded * (1f - flight);
        if (!float.IsFinite(poseShift)) poseShift = 0f;
        c.VisualDrop = poseShift;
        if (o == player)
        {
            LastShiftL = plan.ShiftL;
            LastShiftR = plan.ShiftR;
            LastDrop = c.Plan.Drop;
            LastDropTarget = plan.DropTarget;
            LastDropSpec = c.Plan.DropNote();
            LastW = c.Plan.W;
            LastDrawOffset = o->DrawOffset.Y;
            LastStair = stair;
            LastFlight = flight;
            LastGrade = c.Path.Slope;
            LastPelvis = c.Pelvis;
            LastPinnedL = c.Stance[0].Pinned;
            LastPinnedR = c.Stance[1].Pinned;
            LastPadL = padS[0];
            LastPadR = padS[1];
            LastGrounded = grounded;
            LastStepPlants = c.Stance[0].Plants + c.Stance[1].Plants;
            LastStepPredictions = c.Stance[0].Predictions + c.Stance[1].Predictions;
            LastWorldUses = worldUses;
            LastTreadHeelL = feetIn[0].GHeel; LastTreadToeL = feetIn[0].GToe;
            LastTreadHeelR = feetIn[1].GHeel; LastTreadToeR = feetIn[1].GToe;
            LastSrcBits = srcBits;
        }
        if (c.Plan.W > 0f) PlanActive++;
        if (mv > 0.5f && c.Plan.W > 0.5f) walkingNow++;
        if (-c.Plan.Drop > largestDrop) largestDrop = -c.Plan.Drop;

        // Pelvis drops in the same frame: add the world-vertical shift to the waist local translation.
        // World -> model units (/ sy), then model -> parent local space (conj(parentR), divide parent scale).
        if (map.Waist > 0 && MathF.Abs(poseShift) > 0.0001f && map.Parents.Length == map.Count && map.Waist < map.Count)
        {
            var parent = map.Parents[map.Waist];
            if (parent >= 0 && parent < map.Count)
            {
                var wLocal = lp[map.Waist];
                var pR = Q(mp[parent].Rotation);
                var ps = mp[parent].Scale;
                var psx = MathF.Abs(ps.X) > 1e-4f ? ps.X : 1f;
                var psy = MathF.Abs(ps.Y) > 1e-4f ? ps.Y : 1f;
                var psz = MathF.Abs(ps.Z) > 1e-4f ? ps.Z : 1f;
                var d = Vector3.Transform(Vector3.UnitY * (poseShift / sy), Quaternion.Conjugate(pR));
                var wPos = V(wLocal.Translation) + new Vector3(d.X / psx, d.Y / psy, d.Z / psz);
                EditPut(c, map.Waist, Q(wLocal.Rotation), true, wPos);
            }
        }

        var waistR = map.Waist > 0 && map.Waist < map.Count ? Q(mp[map.Waist].Rotation) : Quaternion.Identity;
        var rootRot = N(t.Rotation);
        if (o == player) { LastReachClampL = LastReachClampR = false; LastReachGapL = LastReachGapR = 0f; }

        for (var f = 0; f < 2; f++)
        {
            var rawShift = f == 0 ? plan.ShiftL : plan.ShiftR;
            var pitch = f == 0 ? plan.PitchL : plan.PitchR;
            var side = f == 0 ? plan.SideL : plan.SideR;
            if (!float.IsFinite(rawShift) || !float.IsFinite(pitch) || !float.IsFinite(side)) continue;
            if (DebugBoost > 1f)
            {
                rawShift *= DebugBoost;
                pitch *= DebugBoost;
                side *= DebugBoost;
            }

            // Kinesis-style ankle correction spring: avoids folding a knee by a whole step in one frame.
            LegIk.Spring(ref c.Corr[f], ref c.CorrV[f], rawShift, 4.74f / AnkleSpring, dt);
            // 脚垫离地（grounded 淡出）时，垂直修正与俯仰/侧倾一起收回（Kinesis TerrainPose）。
            var shift = c.Corr[f] * grounded;
            pitch *= grounded;
            side *= grounded;
            Vector3 adjust = new(0f, shift, 0f);
            if (StairsOn)
            {
                // 逐脚钉真实踏面 / 摆动时预测下一级踏面 / 水平锚点牵引（Kinesis StairFoot）。
                var step = c.Stance[f];
                var extra = step.Solve(f, pos, awS[f], twS[f], hwS[f], sy, feetIn[f], c.Path, poseShift, dt, gait, probe);
                if (DebugBoost > 1f) extra *= DebugBoost;
                var w = step.Weight;
                adjust = Vector3.Lerp(adjust, extra, w);
                pitch *= 1f - w;
                side *= 1f - w;
            }
            if (adjust.LengthSquared() < 1e-6f && MathF.Abs(pitch) < MinPitch && MathF.Abs(side) < MinSide) continue;
            ShiftSignificant++;

            var fwd = Tt[f] - A[f];
            fwd.Y = 0f;
            // 世界空间修正量（Y 抬落 + StairFoot 的水平牵引）→ 模型空间：逆根旋转、除以根缩放。
            var target = A[f] + Vector3.Transform(adjust, Quaternion.Conjugate(rootRot)) / sy;
            // Knee direction: animated bend plane when well defined, blended into the waist facing as the leg straightens.
            // 硬阈值（bend² > 0.0004）在腿快伸直时会在两帧之间把膝盖甩到另一边（"膝盖抽一下"）；改成按 bend 长度平滑混合。
            var axis = A[f] - H[f];
            var leg = K[f] - H[f];
            var bend = leg - axis * (Vector3.Dot(leg, axis) / MathF.Max(axis.LengthSquared(), 1e-7f));
            var bendLen = bend.Length();
            var waistFwd = Vector3.Transform(map.Forward, waistR);
            var wBend = LegIk.SmoothStep(0.015f, 0.05f, bendLen);
            var facing = wBend <= 0f || bendLen < 1e-6f
                ? waistFwd
                : Vector3.Normalize(Vector3.Lerp(waistFwd, bend / bendLen, wBend));
            if (!(facing.LengthSquared() > 1e-8f) || !float.IsFinite(facing.X + facing.Y + facing.Z)) facing = waistFwd;
            if (!LegIk.Solve(H[f], K[f], A[f], target, facing, out var q1, out var q2, out var reached, out var clamped, SoftKnee)) continue;
            if (o == player)
            {
                var gap = Vector3.Distance(reached, target) * sy;
                if (f == 0) { LastReachClampL = clamped; LastReachGapL = float.IsFinite(gap) ? gap : 0f; }
                else { LastReachClampR = clamped; LastReachGapR = float.IsFinite(gap) ? gap : 0f; }
            }

            var total = q2 * q1;
            TurnEdit(c, map, mp, f * 5 + 0, map.Thigh[f], Quaternion.Identity, q1);
            TurnEdit(c, map, mp, f * 5 + 1, map.Knee[f], q1, total);
            TurnEdit(c, map, mp, f * 5 + 2, map.Foot[f], total, LegIk.Tilt(fwd, pitch, side));
            if (skirtFollow > 0f && MathF.Abs(q1.W) < 0.9997f)
            {
                TurnEdit(c, map, mp, f * 5 + 3, map.SkirtF[f], Quaternion.Identity, Quaternion.Slerp(Quaternion.Identity, q1, skirtFollow));
                TurnEdit(c, map, mp, f * 5 + 4, map.SkirtS[f], Quaternion.Identity, Quaternion.Slerp(Quaternion.Identity, q1, skirtFollow * SkirtSecond));
            }
            if (MathF.Abs(adjust.Y) > largestLift) largestLift = MathF.Abs(adjust.Y);
        }

        EaseCorrections(c, dt, mv);
        if (c.EditCount == 0) return;

        // Validate the whole batch before touching the pose (Kinesis PoseEdits.Valid).
        for (var k = 0; k < c.EditCount; k++)
        {
            var q = c.EditRot[k];
            var l2 = q.LengthSquared();
            if (!(l2 > 0.999f && l2 < 1.001f) || !float.IsFinite(q.X + q.Y + q.Z + q.W)) { c.EditCount = 0; return; }
            if (c.EditMove[k] && !(c.EditTrans[k].LengthSquared() < 4f)) { c.EditCount = 0; return; }
        }

        var wrote = false;
        for (var k = 0; k < c.EditCount; k++)
        {
            var idx = c.EditBone[k];
            if (idx < 1 || idx >= map.Count) continue;
            var bone = pose->AccessBoneLocalSpace(idx);
            if (bone == null) continue;
            var q = Quaternion.Normalize(c.EditRot[k]);
            bone->Rotation.X = q.X;
            bone->Rotation.Y = q.Y;
            bone->Rotation.Z = q.Z;
            bone->Rotation.W = q.W;
            if (c.EditMove[k])
            {
                var tr = c.EditTrans[k];
                bone->Translation.X = tr.X;
                bone->Translation.Y = tr.Y;
                bone->Translation.Z = tr.Z;
            }
            wrote = true;
        }
        if (!wrote) return;
        WroteBones++;

        var after = pose->GetSyncedPoseModelSpace();
        adjusting++;
        Solved++;
        if (after != null && after->Data != null)
        {
            c.Wrote = true;
            c.WrotePose = (nint)pose;
            c.WroteBone = map.Thigh[MathF.Abs(plan.ShiftL) >= MathF.Abs(plan.ShiftR) ? 0 : 1];
            c.WroteRot = Q(after->Data[c.WroteBone].Rotation);
            c.WroteFrame = frame;
        }
    }

    // ── 收尾与诊断 ────────────────────────────────────────────────────────────

    private void ReleaseLocked()
    {
        foreach (var (_, c) in chars)
        {
            c.VisualDrop = 0f;
        }
        chars.Clear();
        Characters = 0;
        active = false;
    }

    public void Release()
    {
        try { lock (gate) ReleaseLocked(); }
        catch (Exception ex) { Plugin.Log.Error(ex, "[Slk] 足部IK: 释放失败"); }
    }

    /// <summary>给 SetDrawOffset 钩子读：这个对象当前要额外下压多少米（本地视觉偏移）。</summary>
    internal float VisualDropOf(nint key)
    {
        try
        {
            lock (gate)
            {
                if (!chars.TryGetValue(key, out var c) || !float.IsFinite(c.VisualDrop)) return 0f;
                return Math.Clamp(c.VisualDrop, -1.5f, 0f);
            }
        }
        catch { return 0f; }
    }

    public void Dispose()
    {
        active = false;
        Release();
        try { world?.Stop(); } catch { }
        try { hook?.Disable(); } catch (Exception ex) { Plugin.Log.Error(ex, "[Slk] 足部IK: 关闭钩子失败"); }
        try { hook?.Dispose(); } catch { }
        hook = null;
    }

    public long GetHookCalls() => Interlocked.Read(ref hookCalls);

    /// <summary>诊断用：列出找到的腿骨与量出来的腿长（报告里用）。</summary>
    public string BoneDump(GameObject* o)
    {
        if (o == null) return "没有角色";
        if (!TryPose(o, out _, out var pose, out var map, out _)) return "拿不到人形骨架或腿骨";
        var m = map!;
        var d = pose->ModelPose.Data;
        var sb = new System.Text.StringBuilder();
        sb.Append($"腿长={m.LegLength:0.###} 站立踝高={m.StandAnkle:0.###} 站趾高={m.StandToe:0.###} " +
                  $"朝向=({m.Forward.X:0.##},{m.Forward.Y:0.##},{m.Forward.Z:0.##})");
        for (var f = 0; f < 2; f++)
        {
            var side = f == 0 ? "左" : "右";
            sb.Append($"\n  {side}: 髋#{m.Thigh[f]}={Fmt(V(d[m.Thigh[f]].Translation))} " +
                      $"膝#{m.Knee[f]}={Fmt(V(d[m.Knee[f]].Translation))} " +
                      $"踝#{m.Foot[f]}={Fmt(V(d[m.Foot[f]].Translation))} " +
                      $"趾#{m.Toe[f]}={Fmt(V(d[m.Toe[f]].Translation))}");
            sb.Append($"\n     大腿={Vector3.Distance(V(d[m.Thigh[f]].Translation), V(d[m.Knee[f]].Translation)):0.###}" +
                      $" 小腿={Vector3.Distance(V(d[m.Knee[f]].Translation), V(d[m.Foot[f]].Translation)):0.###}");
        }
        return sb.ToString();
    }

    private static string Fmt(Vector3 v) => $"({v.X:0.###},{v.Y:0.###},{v.Z:0.###})";
}
