using System;
using System.Numerics;

namespace Slk.Character;

/// <summary>
/// 一个角色每帧的落脚规划。
///
/// 原版 Lightwarden 的 <c>FootPlan</c>（plugin/FootIkMath.cs，AGPL v3）按行移植。
/// 它才是我上一版缺的那一半：不是"把脚拉到地面"就完了，而是每只脚有自己的
/// 「站定时贴地 / 走起来较软」两个权重、一条临界阻尼弹簧跟地面、一个落差下压（Drop），
/// 所以上台阶、下斜坡、跑动时才不会一跳一跳。
/// </summary>
internal sealed class FootPlan
{
    public const float MaxPitch = 0.4363f;
    /// <summary>精确网格同一坡面允许的最大俯仰（约 43°）：原版 25° 上限只适用于射线把陡坡当台阶的情况；
    /// 对同一连续坡面放宽，上/下陡斜坡时脚掌才能真正贴住坡面。</summary>
    public const float MaxPitchExact = 0.75f;
    public const float MaxRoll = 0.2618f;
    public const float WeightTime = 0.2f;
    public const float PlantTime = 0.15f;
    public const float LevelSettle = 0.2f;
    public const float LevelJump = 0.02f;
    public const float PitchSettle = 0.15f;
    public const float DropSettle = 0.2f;
    public const float PlantTimeMoving = 0.05f;
    public const float LevelSettleMoving = 0.07f;
    public const float PitchSettleMoving = 0.08f;
    public const float StanceSlow = 0.5f, StanceFast = 1.5f;
    public const float SideMax = 0.5774f;
    public const float SeenUnderMax = 0.25f;
    public const float WalkDropShare = 0.4f;

    /// <summary>开发版实时调参：时间常数 / 角度上限 / 门限（默认值 = 本类 0.9.0.0 常量）。</summary>
    public struct Tuning
    {
        public float WeightTime, PlantTime, PlantTimeMoving;
        public float LevelSettle, LevelSettleMoving, LevelJump;
        public float PitchSettle, PitchSettleMoving, DropSettle;
        public float StanceSlow, StanceFast, SpeedFastLo, SpeedFastHi;
        public float MaxPitchDeg, MaxPitchExactDeg, MaxRollDeg, SideMax;
        public float SeenUnderMax, WalkDropShare, StandGate, DropClampFactor, FoldFloor;
        public float UpGateLo, UpGateHi, WalkUpLo, WalkUpHi;

        public static Tuning Default => new()
        {
            WeightTime = FootPlan.WeightTime,
            PlantTime = FootPlan.PlantTime,
            PlantTimeMoving = FootPlan.PlantTimeMoving,
            LevelSettle = FootPlan.LevelSettle,
            LevelSettleMoving = FootPlan.LevelSettleMoving,
            LevelJump = FootPlan.LevelJump,
            PitchSettle = FootPlan.PitchSettle,
            PitchSettleMoving = FootPlan.PitchSettleMoving,
            DropSettle = FootPlan.DropSettle,
            StanceSlow = FootPlan.StanceSlow,
            StanceFast = FootPlan.StanceFast,
            SpeedFastLo = 0.5f,
            SpeedFastHi = 3.0f,
            MaxPitchDeg = 25f,
            MaxPitchExactDeg = 43f,
            MaxRollDeg = 15f,
            SideMax = FootPlan.SideMax,
            SeenUnderMax = FootPlan.SeenUnderMax,
            WalkDropShare = FootPlan.WalkDropShare,
            StandGate = 0.05f,
            DropClampFactor = 1.5f,
            FoldFloor = 0.03f,
            UpGateLo = 0.10f,
            UpGateHi = 0.18f,
            WalkUpLo = 0.25f,
            WalkUpHi = 0.40f,
        };
    }

    /// <summary>本实例当前使用的调参组；FootIk.Solve 每帧从配置拷贝进来。</summary>
    public Tuning Tune = Tuning.Default;

    /// <summary>整体权重（0=完全不接管，1=完全接管）。</summary>
    public float W;

    /// <summary>
    /// 响应速度倍率（1 = 原版数值）。所有"多少秒稳定下来"的时间都除以它：
    /// &gt;1 更跟手（硬），&lt;1 更绵（软）。原版把这几条时间写成了 const，
    /// 玩家没法调；这里开个口子，手感不好时不用改代码。
    /// </summary>
    public float Response = 1f;

    /// <summary>
    /// 实验：低点判定（0.8.17.0）。打开后：
    ///   ① 脚趾射线探到的地面比脚后跟**低**很多时（原来只认高点、低处直接无视），脚掌朝低点俯下去（最大 25°）；
    ///   ② 踩实的脚其地面本身低于根平面时，即使两只脚都在低处，也允许身体下压（Drop → waist 姿势下沉）去够
    ///      （原来必须至少一只脚还踩在根平面 ±5 cm 内才沉）；
    ///   ③ 下压上限统一为 max(MaxDrop, MaxLift)（0.8.22.0 起不再有可把下沉关掉的比例开关）；
    ///   ④ 悬空脚：站定时某只脚底下的地面低于根平面（超过 1.5×MaxDrop 的旧弃权线也照做），身体下压额度
    ///      放宽到 MaxLift、这只脚按"低处地面 + 站立踝高"的绝对位置伸腿去够，另一只脚用 +shift 屈膝钉在原地；
    ///      权重不再被原版那对对称 Up 门（表情/蹲姿用）判掉，按 <see cref="LowReachTime"/> 平滑"吸"过去。
    ///      Drop 写进 waist 骨局部平移（姿势层，同帧生效），脚踝目标同时把 Drop 补偿掉；不改 Position。
    /// 下压量本身仍然受 MaxLift / 脚踝位移的既有上限约束；只沉身体视觉偏移，不动 Position。
    /// </summary>
    public bool LowGround;


    /// <summary>悬空脚被"吸"到低处地面所需的时间常数（秒）；越大越慢越柔。</summary>
    public float LowReachTime = 0.25f;

    public readonly float[] Planted = new float[2];
    public readonly float[] Follow = new float[2];
    public readonly float[] Level = new float[2];
    public readonly float[] LevelRaw = new float[2], Off = new float[2], OffV = new float[2];
    public readonly float[] PitchS = new float[2], PitchV = new float[2];
    public readonly float[] SideS = new float[2], SideV = new float[2];
    public readonly bool[] Started = new bool[2];
    /// <summary>低点/深低点分类的滞回状态（进入后要回升过死区才退出，避免平台边沿逐帧抖动）。</summary>
    public readonly bool[] LowHold = new bool[2];
    public readonly bool[] DeepHold = new bool[2];
    public float Drop, DropV;
    public float RootRaw = float.NaN;

    // ── 躯干下沉状态机（严格规范，见 Update 中「躯干下沉严格规范」） ────────────
    public bool DropActive;
    public float DropLost;
    public float DropHold;
    public float DropDemandRaw;
    public bool DiagAnchor;
    public float DiagAnchorRel = float.NaN;
    public float DiagDropCap = float.NaN;
    public float DiagHighCap = float.NaN;

    public struct Foot
    {
        public bool Valid;
        public float GHeel, GToe;
        public float Span;
        public float Up;
        public float Speed;
        public float HipDy, HipDh, LegLen;
        /// <summary>腿完全折起时髋到踝的最小距离 |大腿-小腿|（世界单位）。</summary>
        public float MinReach;
        public float Side;
        /// <summary>支撑面法线 Y（1 = 水平平台；明显小于 1 = 斜坡），供地形分类与诊断使用。</summary>
        public float NormalY;
        /// <summary>这只脚的地面来自真实碰撞网格的同一支撑面（GHeel/GToe 是同一平面的外推）。
        /// 此时不能再把"脚尖比脚跟低"当成跨平台深低点接管，否则陡坡/楼梯上会把整个人往下拽。</summary>
        public bool Exact;
        /// <summary>这只脚的踏面来自 WorldGround 可视模型层（不是碰撞面）。楼梯里碰撞斜坡会浮在踏面之上，
        /// 此时「根平面」不是真正的落脚面，站定也要允许身体下沉去够踏面。</summary>
        public bool Model;
    }

    public struct Input
    {
        public bool Eligible;
        public float SpeedWeight;
        public float Moving;
        /// <summary>角色几乎没有位移（站立 / 原地转身）：低点下沉期间两只脚必须钉在各自平台上。</summary>
        public bool InPlace;
        public float GRoot;
        /// <summary>根位置本身命中真实地面（非兜底），可作为下沉锚点。</summary>
        public bool RootGrounded;
        /// <summary>根节点处"看见"的地面（屏幕深度）；没有就给 NaN。</summary>
        public float GRootSeen;
        public float Roll;
        /// <summary>台阶平滑已经下压了多少（避免与我们重复计算）。</summary>
        public float X;
        public float Applied;
        public float MaxLift, MaxDrop;
        public float Dt;
        public Foot L, R;
    }

    public struct Output
    {
        public float ShiftL, ShiftR;
        public float PitchL, PitchR;
        public float SideL, SideR;
        public float WeightL, WeightR;
        public float DropTarget;
    }

    public void Reset()
    {
        W = 0f; Drop = 0f; DropV = 0f; RootRaw = float.NaN;
        DropActive = false; DropLost = 0f; DropHold = 0f; DropDemandRaw = 0f;
        DiagAnchor = false; DiagAnchorRel = float.NaN;
        for (var f = 0; f < 2; f++)
        {
            Planted[f] = 0f; Follow[f] = 0f; Level[f] = 0f; LevelRaw[f] = 0f;
            Off[f] = 0f; OffV[f] = 0f; PitchS[f] = 0f; PitchV[f] = 0f;
            SideS[f] = 0f; SideV[f] = 0f; Started[f] = false;
            LowHold[f] = false; DeepHold[f] = false;
        }
    }

    /// <summary>一只脚相对根节点地面要抬多少、要俯仰多少。</summary>
    public void Ground(in Foot f, float gRoot, out float raise, out float pitch, bool lowGround = false, float lowDropMin = 0.35f,
                       bool allowToeTakeover = true)
    {
        raise = f.GHeel - gRoot;
        pitch = 0f;
        if (!(f.Span > 0.04f) || !float.IsFinite(f.GToe)) return;
        var rise = f.GToe - f.GHeel;
        var maxPitch = Math.Clamp(Tune.MaxPitchDeg, 1f, 80f) * (MathF.PI / 180f);
        var maxPitchExact = Math.Clamp(Tune.MaxPitchExactDeg, 1f, 80f) * (MathF.PI / 180f);
        if (f.Exact)
        {
            // 精确网格：GHeel/GToe 来自同一张支撑平面，rise/span 就是真实坡度，直接按坡面俯仰（不触发跨平台接管）。
            pitch = Math.Clamp(MathF.Atan2(rise, f.Span), -maxPitchExact, maxPitchExact);
            return;
        }
        var slopeMax = f.Span * MathF.Tan(maxPitch) + 0.02f;
        if (MathF.Abs(rise) <= slopeMax) pitch = Math.Clamp(MathF.Atan2(rise, f.Span), -maxPitch, maxPitch);
        else if (rise > 0f) raise = f.GToe - gRoot;
        else if (lowGround)
        {
            var toeBelow = f.GToe - gRoot;
            var heelNearPlane = f.GHeel - gRoot > -0.10f;
            // 深低点接管：脚跟还在根平面附近（围栏/台阶边），脚趾却探到明显更低的平台。
            // 这时把**整个脚**的落点交给脚趾的低点（与上行台阶"用趾高点"完全对称），
            // 不再只做 25° 点脚尖 —— 否则脚跟射线一直命中围栏沿，脚永远只在原地小幅俯仰。
            // 只对深落差（超过 lowDropMin，约 MaxDrop）启用，普通楼梯边沿仍保持脚跟支撑。
            if (allowToeTakeover && heelNearPlane && toeBelow < -lowDropMin)
            {
                raise = toeBelow;
                pitch = 0f;
            }
            else pitch = -maxPitch;
        }
    }

    public void Update(in Input inp, out Output o)
    {
        o = default;
        var dt = Math.Clamp(float.IsFinite(inp.Dt) ? inp.Dt : 1f / 60f, 1e-4f, 0.25f);
        var rk = float.IsFinite(Response) ? Math.Clamp(Response, 0.25f, 4f) : 1f;
        var mv = inp.Eligible && float.IsFinite(inp.Moving) ? Math.Clamp(inp.Moving, 0f, 1f) : 0f;
        var wTarget = inp.Eligible ? Math.Clamp(MathF.Max(inp.SpeedWeight, mv), 0f, 1f) : 0f;
        W = LegIk.Approach(W, wTarget, dt * rk / MathF.Max(Tune.WeightTime, 0.005f));
        var omegaL0 = 4.74f * rk / MathF.Max(Tune.LevelSettle + (Tune.LevelSettleMoving - Tune.LevelSettle) * mv, 0.005f);
        var omegaP = 4.74f * rk / MathF.Max(Tune.PitchSettle + (Tune.PitchSettleMoving - Tune.PitchSettle) * mv, 0.005f);
        var plantTime = MathF.Max(Tune.PlantTime + (Tune.PlantTimeMoving - Tune.PlantTime) * mv, 0.005f) / rk;
        var dRoot = float.IsFinite(RootRaw) && float.IsFinite(inp.GRoot) ? inp.GRoot - RootRaw : 0f;
        if (float.IsFinite(inp.GRoot)) RootRaw = inp.GRoot;
        Span<float> raise = stackalloc float[2];
        Span<float> pitch = stackalloc float[2];
        Span<bool> ok = stackalloc bool[2];
        Span<bool> low = stackalloc bool[2];    // 脚底地面低于根平面（低点脚）
        Span<bool> deep = stackalloc bool[2];   // 低得超过原版弃权线（1.5×MaxDrop）：悬空脚
        Span<float> upCorr = stackalloc float[2];
        Span<float> foldCap = stackalloc float[2]; // 每只脚完全折起前还能往上抬多少（= MaxLift - 最小髋踝距）
        var reachTime = Math.Clamp(float.IsFinite(LowReachTime) ? LowReachTime : 0.25f, 0.05f, 1.5f) / rk;
        for (var f = 0; f < 2; f++)
        {
            var ft = f == 0 ? inp.L : inp.R;
            ok[f] = ft.Valid && inp.Eligible && float.IsFinite(ft.GHeel) && float.IsFinite(inp.GRoot);
            raise[f] = 0f; pitch[f] = 0f;
            if (ok[f]) Ground(ft, inp.GRoot, out raise[f], out pitch[f], LowGround, inp.MaxDrop, !ft.Exact);
            // 低点 / 深低点带滞回：进入阈值 -5 cm / -1.5×MaxDrop，退出阈值 -2 cm / -1.15×MaxDrop。
            // 没有这个死区，脚在台阶/平台边沿轻微起伏时 deep 会逐帧翻转，Drop 目标就在 0 与最低点之间抽。
            var wasLow = LowHold[f];
            var wasDeep = DeepHold[f];
            // 低点判定包含斜坡：脚比根平面低超过 5 cm 就算低点（下坡前脚、上坡后脚都会触发）。
            // 斜坡上的过深由下面的"高平台脚折叠上限"和平面聚类兜住，不能再整类排除，否则斜坡下沉 IK 直接失效。
            var lowNow = ok[f] && LowGround && (raise[f] < -0.05f || (wasLow && raise[f] < -0.02f));
            LowHold[f] = lowNow;
            var deepNow = lowNow && (raise[f] < -1.5f * inp.MaxDrop || (wasDeep && raise[f] < -1.15f * inp.MaxDrop));
            DeepHold[f] = deepNow;
            low[f] = lowNow;
            deep[f] = deepNow;
            // 站定时把脚掌放到"低处地面 + 站立踝高"的绝对位置：原版 shift 只是加在动画脚踝上的偏移，
            // 悬空/下探姿势的脚踝本来就不在站立高度（Up≠0），直接用偏移会差 Up×腿长 那么多。
            // 补偿量 = -Up×腿长（悬空脚踝偏低 Up<0 → 目标反而要往上抬回平台的踝高）。
            var legW = ft.LegLen > 0.05f && float.IsFinite(ft.LegLen) ? ft.LegLen : 0f;
            // 低点脚始终做绝对踝高补偿：目标脚踝 = 对应平台高度 + 站立踝高，与动画脚踝当前高低无关。
            // 不能随着 Moving 淡出 —— 淡出后动画脚踝偏低（Up<0）时目标会整体下沉 Up×腿长，
            // 走动 / 原地转身时低平台那只脚就会直接插进地里。摆腿回收由上面的权重门负责，不靠这里削补偿。
            upCorr[f] = low[f] && legW > 0f ? -ft.Up * legW : 0f;
            var minReach = ft.MinReach > 1e-4f && float.IsFinite(ft.MinReach) ? ft.MinReach : 0.123f * legW;
            foldCap[f] = legW > 0f ? MathF.Max(MathF.Max(Tune.FoldFloor, 0f) * legW, inp.MaxLift - minReach) : inp.MaxLift;
            var plantedTarget = 0f;
            var followTarget = 0f;
            if (ok[f])
            {
                if (low[f])
                {
                    // 脚底地面低于根平面：低点脚 / 悬空脚，不能再套原版那对对称的 Up 门
                    //（那套门是给表情/蹲姿用的，悬空姿势的脚踝天然不在站立高度，会被 stand=0 整个判掉）。
                    // 深低点直接给满权重；浅低点只在脚没有抬得很高（摆腿/收起）时接管。
                    // 走动时不再硬切到 mv<0.05 的旧分支（那会在 0.05 处让权重和支撑脚保护同时跳变）：
                    // 深低点脚在走动中仍保持接管，只在脚真的快速摆动+抬起时按 mv 渐弱，避免把摆腿硬吸下去。
                    var standLow = deep[f] ? 1f : 1f - LegIk.SmoothStep(0.25f, 0.40f, ft.Up);
                    var gate = 1f;
                    if (mv > 0f)
                    {
                        var footFast = float.IsFinite(ft.Speed) ? LegIk.SmoothStep(Tune.StanceSlow, Tune.StanceFast, MathF.Abs(ft.Speed)) : 0f;
                        var lifted = LegIk.SmoothStep(0.12f, 0.30f, ft.Up);
                        gate = 1f - (deep[f] ? 0.70f : 0.85f) * footFast * lifted * mv;
                    }
                    plantedTarget = standLow * gate;
                    followTarget = standLow * gate;
                }
                else
                {
                    var stand = (1f - LegIk.SmoothStep(Tune.UpGateLo, Tune.UpGateHi, ft.Up)) * (1f - LegIk.SmoothStep(Tune.UpGateLo, Tune.UpGateHi, -ft.Up));
                    var walk = (float.IsFinite(ft.Speed) ? 1f - LegIk.SmoothStep(Tune.StanceSlow, Tune.StanceFast, ft.Speed) : stand)
                               * (1f - LegIk.SmoothStep(Tune.WalkUpLo, Tune.WalkUpHi, MathF.Abs(ft.Up)));
                    plantedTarget = stand + (walk - stand) * mv;
                    followTarget = stand + (1f - stand) * mv;
                }
                // 低点模式下身体已经下沉、脚又没有在平移（站立 / 原地转身）时，两只脚都必须钉死在自己的平台上。
                // 原版 Up 门会在转身动画抬脚（Up>0.1）时把高台那只脚的权重清零，脚就脱离平台、被已下沉的身体带进地里。
                if (LowGround && inp.InPlace && (DropActive || Drop < -0.02f))
                {
                    plantedTarget = 1f;
                    followTarget = 1f;
                }
                // 原版的"太深就放弃接管"对 deep 脚改为由它自己伸腿去够（落点由 LegIk 夹到可达范围）
                var rel = (Started[f] ? Level[f] - inp.GRoot : raise[f]) - inp.X;
                if (rel > inp.MaxLift || (rel < -Tune.DropClampFactor * inp.MaxDrop && !deep[f])) { plantedTarget = 0f; followTarget = 0f; }
            }
            var ftTime = deep[f] ? reachTime : plantTime;
            Planted[f] = LegIk.Approach(Planted[f], plantedTarget, dt / ftTime);
            Follow[f] = LegIk.Approach(Follow[f], followTarget, dt / ftTime);
            if (ok[f])
            {
                var level = inp.GRoot + raise[f];
                var side = float.IsFinite(ft.Side) && inp.Roll > 0f ? Math.Clamp(ft.Side, -Tune.SideMax, Tune.SideMax) : 0f;
                if (!Started[f])
                {
                    LevelRaw[f] = level; Off[f] = 0f; OffV[f] = 0f;
                    PitchS[f] = pitch[f]; PitchV[f] = 0f;
                    SideS[f] = side; SideV[f] = 0f;
                    Started[f] = true;
                }
                else
                {
                    var d = level - LevelRaw[f];
                    // 根节点自己的地面跳了 → 那是整块地在动，不当作"脚要追"，把误差吸收掉
                    if (MathF.Abs(d) > Tune.LevelJump && MathF.Abs(d - dRoot) > Tune.LevelJump) Off[f] -= d;
                    var omegaL = omegaL0;
                    if (mv > 0f)
                    {
                        var fast = float.IsFinite(ft.Speed) ? LegIk.SmoothStep(Tune.SpeedFastLo, Tune.SpeedFastHi, ft.Speed) : 1f;
                        var settle = MathF.Max(Tune.LevelSettle + (Tune.LevelSettleMoving * (0.35f + 0.65f * fast) - Tune.LevelSettle) * mv, 0.005f) / rk;
                        omegaL = 4.74f / settle;
                    }
                    LegIk.Spring(ref Off[f], ref OffV[f], 0f, omegaL, dt);
                    LegIk.Spring(ref PitchS[f], ref PitchV[f], pitch[f], omegaP, dt);
                    LegIk.Spring(ref SideS[f], ref SideV[f], side, omegaP, dt);
                    LevelRaw[f] = level;
                }
                Level[f] = LevelRaw[f] + Off[f];
            }
            else if (Planted[f] <= 0f && Follow[f] <= 0f) Started[f] = false;
        }

        // ══ 躯干下沉（Drop）严格规范 v0.8.21.0 ═════════════════════════════════
        // 仅作用于低点判定模式（LowGround）。关闭低点判定时走下面原来的老公式，保持旧行为不变。
        // D4 物理上限：低点模式 = min(max(MaxDrop, MaxLift), 高平台脚折叠上限)。
        // 只要还有一只脚踩在比最低脚更高的平台上，身体下沉就必须靠这只脚屈膝（+shift）把脚留在平台上；
        // 它能贡献的抬升最多是"完全折起"前的余量 foldCap = MaxLift - 最小髋踝距。
        // 下陷高度超过这个余量，高平台那只脚就会被拉离平台、人被吸进地里。
        var highFootCap = float.PositiveInfinity;
        if (LowGround)
        {
            var lowMinRaise = float.PositiveInfinity;
            for (var f = 0; f < 2; f++)
                if (ok[f] && low[f] && raise[f] < -0.035f) lowMinRaise = MathF.Min(lowMinRaise, raise[f]);
            if (float.IsFinite(lowMinRaise))
            {
                for (var f = 0; f < 2; f++)
                {
                    if (!ok[f] || raise[f] <= lowMinRaise + 0.06f) continue;
                    // 高脚按这个下沉量需要贡献的 +shift = (raise_high - X) + d + upCorr_high ≤ foldCap
                    var budget = foldCap[f] - MathF.Max(0f, raise[f] - inp.X) - MathF.Max(0f, upCorr[f]);
                    if (budget < highFootCap) highFootCap = budget;
                }
            }
        }
        var dropCap = LowGround
            ? MathF.Max(0f, MathF.Min(MathF.Max(inp.MaxDrop, inp.MaxLift), highFootCap))
            : inp.MaxDrop;
        DiagDropCap = dropCap;
        DiagHighCap = highFootCap;
        var dropTarget = 0f;

        if (!LowGround)
        {
            // ── 原版 Lightwarden Drop（低点判定关） ─────────────────────────────
            float minRel = float.PositiveInfinity, maxRel = float.NegativeInfinity;
            float minRelGround = float.PositiveInfinity;
            var any = false;
            for (var f = 0; f < 2; f++)
            {
                if (!ok[f] || !Started[f]) continue;
                var rel = Level[f] - inp.GRoot - inp.X;
                maxRel = MathF.Max(maxRel, rel);
                if (Planted[f] < 0.5f) continue;
                minRel = MathF.Min(minRel, rel);
                minRelGround = MathF.Min(minRelGround, Level[f] - inp.GRoot);
                any = true;
            }
            // 「够得着」的下沉量：脚底地面比根平面低 rel 时，腿要再往下够 rel，身体就必须沉这么多
            //（rel - 髋踝高差 + 腿伸直时的髋踝距），否则腿拉直到极限也够不着，LegIk 只能把脚夹在可达边缘。
            // 原版只在移动（mv>0）时算它；现在站定遇到「模型踏面」时也要用（见下）。
            var walkTarget = 0f;
            if (any)
            {
                var anyLeg = false;
                for (var f = 0; f < 2; f++)
                {
                    if (!ok[f] || !Started[f] || Planted[f] < 0.5f) continue;
                    var ft = f == 0 ? inp.L : inp.R;
                    var rel = Level[f] - inp.GRoot - inp.X;
                    float t;
                    if (ft.LegLen > 0f && float.IsFinite(ft.HipDy + ft.HipDh + ft.LegLen) && ft.HipDh < ft.LegLen)
                        t = rel - ft.HipDy + MathF.Sqrt(ft.LegLen * ft.LegLen - ft.HipDh * ft.HipDh);
                    else t = rel;
                    walkTarget = anyLeg ? MathF.Min(walkTarget, t) : t;
                    anyLeg = true;
                }
                walkTarget = Math.Clamp(MathF.Min(0f, walkTarget), -inp.MaxDrop * Tune.WalkDropShare, 0f);
            }
            if (any || mv > 0f)
            {
                var reach = any ? Math.Clamp(MathF.Min(0f, minRel), -inp.MaxDrop, 0f) : 0f;
                var seenUnder = float.IsFinite(inp.GRootSeen) && float.IsFinite(inp.GRoot)
                    ? Math.Clamp(inp.GRootSeen - inp.GRoot, -Tune.SeenUnderMax, 0f) : 0f;
                var standGate = any && maxRel - seenUnder > -Tune.StandGate;
                // 站定踩在可视模型踏面上（碰撞斜坡浮在踏面之上）：原版 standGate 只认「脚底地面在根平面 5 cm 内」，
                // 站定就永远不沉身 → 腿够不到踏面，脚被 LegIk 夹在斜坡高度上虚踩（原地转圈 mv>0 走 walkTarget 沉了身，
                // 所以转圈时反而踩得准）。踏面来自模型层时，站定也按 walkTarget 沉到「刚好够得着」，
                // 与 mv=1 的取值相同，停下 / 转圈之间连续不跳变；原 gate 已放行的情况（一只脚在根平面附近）保持原样用 reach。
                var tread = inp.L.Model || inp.R.Model;
                var standDrop = standGate ? reach : tread ? walkTarget : 0f;
                dropTarget = (standDrop * (1f - mv) + walkTarget * mv) * W;
            }
        }
        else
        {
            // D1 几何唯一依据：下沉需求只由「脚底支撑面相对根平面的真实高差」决定，
            //    不引用 Moving / SpeedWeight / Foot.Speed / Foot.Up / Planted / Follow。
            //    站立与移动走完全相同的公式，所以任何移动、步频、摆腿都不会把下沉需求清零。
            // D2 锚点：至少有一只有效脚仍贴在根平面（raise > -0.08）或根位置本身命中真实平面；
            //    两只脚都离开根平面（真正走离/掉落）时不允许靠低点把身体硬拽下去。
            // D3 需求脚：有效、已启动、低点滞回 LowHold 为真，且脚底地面本身低于根平面（raise < -3.5 cm，
            //    用不含台阶平滑 X 的 raise 判定，避免下台阶瞬间 X>0 被误当成低点）。
            //    深度 = -(raise - X)（X 为台阶平滑已经扣掉的视觉偏移，避免与 Drop 重复计算）。
            // D4 上限：cap = min(max(MaxDrop, MaxLift), 高平台脚折叠余量)；站立与移动共用同一 cap。
            // D5 锁定与释放：进入阈值 3.5 cm；保持阈值 1.5 cm；锚点仍在而需求短暂消失保留 0.14 s，
            //    锚点丢失保留 0.08 s。保持期间若需求深度变化（平台切换/移动落点变化）立即按新深度更新，
            //    保证“每一次移动”都精确跟随，同时避免单帧缺失或边沿闪烁。
            var maxRaise = float.NegativeInfinity;
            var demandRel = 0f;
            var hasDemand = false;
            for (var f = 0; f < 2; f++)
            {
                if (!ok[f] || !Started[f]) continue;
                if (raise[f] > maxRaise) maxRaise = raise[f];
                if (!low[f]) continue;
                var raisedBelow = raise[f] < -0.035f;   // 地面本身更低，排除 X 造成的假需求
                var rel = raise[f] - inp.X;             // 含台阶平滑补偿后的实际还差多少
                if (raisedBelow && rel < -0.015f && (!hasDemand || rel < demandRel))
                {
                    demandRel = rel;
                    hasDemand = true;
                }
            }

            var anchor = inp.RootGrounded || (float.IsFinite(maxRaise) && maxRaise > -0.08f);
            var rawDepth = hasDemand ? MathF.Min(-demandRel, dropCap) : 0f;
            DiagAnchor = anchor;
            DiagAnchorRel = maxRaise;
            DropDemandRaw = rawDepth;

            if (!inp.Eligible || dropCap <= 1e-5f)
            {
                DropActive = false;
                DropHold = 0f;
                DropLost = 0f;
            }
            else if (DropActive)
            {
                if (anchor && rawDepth > 0.015f)
                {
                    DropHold = rawDepth;   // 逐帧精确跟随移动中的落点变化
                    DropLost = 0f;
                }
                else
                {
                    DropLost += dt;
                    if (DropLost >= (anchor ? 0.14f : 0.08f))
                    {
                        DropActive = false;
                        DropHold = 0f;
                        DropLost = 0f;
                    }
                }
            }
            else if (anchor && rawDepth > 0.035f)
            {
                DropActive = true;
                DropHold = rawDepth;
                DropLost = 0f;
            }
            dropTarget = DropActive ? -MathF.Min(DropHold, dropCap) * W : 0f;
        }

        LegIk.Spring(ref Drop, ref DropV, dropTarget, 4.74f * rk / MathF.Max(Tune.DropSettle, 0.005f), dt);
        Drop = Math.Clamp(Drop, -dropCap, 0f);
        if (Drop > -1e-4f && MathF.Abs(DropV) < 1e-3f && dropTarget == 0f) { Drop = 0f; DropV = 0f; }
        o.DropTarget = dropTarget;

        for (var f = 0; f < 2; f++)
        {
            var w = W * Follow[f];
            var shift = 0f;
            var p = 0f;
            var r = 0f;
            if (w > 0f && Started[f])
            {
                // 悬空脚（deep）：下限放到腿长之外一点 —— 够不着时解算器自己夹到 maxR（腿伸直指向落点），
                // 够得着就正好踩在平台上；普通脚维持原版的 1.5×MaxDrop 上限。
                var lo = -inp.MaxDrop * Tune.DropClampFactor;
                if (deep[f])
                {
                    var legLen = f == 0 ? inp.L.LegLen : inp.R.LegLen;
                    if (!(legLen > 0.05f) || !float.IsFinite(legLen)) legLen = inp.MaxDrop * 2.5f;
                    lo = -MathF.Max(inp.MaxDrop * Tune.DropClampFactor, legLen * 1.1f);
                }
                var hi = MathF.Min(inp.MaxLift, foldCap[f]);
                // Kinesis 式姿势骨盆下沉：Drop 是本帧即将写进 waist 局部位移的下沉量。
                // 目标踝必须把它当前这一帧的下沉一起补偿掉，否则会慢一帧、看起来脚被身体带进地里。
                var poseApplied = inp.Applied + Drop;
                shift = Math.Clamp(Level[f] - inp.GRoot - poseApplied + upCorr[f], lo, hi) * w;
                p = PitchS[f] * w;
                var maxRollRad = Math.Clamp(Tune.MaxRollDeg, 0f, 80f) * (MathF.PI / 180f);
                r = Math.Clamp(SideS[f] * Math.Clamp(inp.Roll, 0f, 1f) * w, -MathF.Tan(maxRollRad), MathF.Tan(maxRollRad));
                // 只要有任何一个输入是 NaN（比如根地面这一帧没读到），Math.Clamp 会把 NaN 原样放出来。
                // 修正量非有限就这一帧不动，绝不让 NaN 流到骨骼解算里。
                if (!float.IsFinite(shift)) shift = 0f;
                if (!float.IsFinite(p)) p = 0f;
                if (!float.IsFinite(r)) r = 0f;
            }
            if (f == 0) { o.ShiftL = shift; o.PitchL = p; o.SideL = r; o.WeightL = w; }
            else { o.ShiftR = shift; o.PitchR = p; o.SideR = r; o.WeightR = w; }
        }
    }

    /// <summary>诊断：把下沉规范的状态压成一行，证明判定为什么开/关。</summary>
    public string DropNote()
    {
        static string Mm(float v) => float.IsFinite(v) ? (v * 1000f).ToString("0") : "无";
        return $"活动={(DropActive ? "是" : "否")}"
               + "｜锚点=" + (DiagAnchor ? "有" : "无") + "(最大raise " + Mm(DiagAnchorRel) + " mm)"
               + "｜需求深度 " + Mm(DropDemandRaw) + " mm"
               + "｜上限 " + Mm(DiagDropCap) + " mm(高脚折叠 " + Mm(DiagHighCap) + ")"
               + "｜保持 " + Mm(DropHold) + " mm"
               + "｜丢失计时 " + DropLost.ToString("0.00") + " s";
    }
}
