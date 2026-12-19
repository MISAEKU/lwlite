using System;
using System.Numerics;

namespace LightwardenLite.Character;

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
    ///   ② 踩实的脚其地面本身低于根平面时，即使两只脚都在低处，也允许身体下压（Drop → DrawOffset.Y）去够
    ///      （原来必须至少一只脚还踩在根平面 ±5 cm 内才沉）；
    ///   ③ 走路时下压比例放宽到 <see cref="LowWalkShare"/>（原来固定 40%）；
    ///   ④ 悬空脚：站定时某只脚底下的地面低于根平面（超过 1.5×MaxDrop 的旧弃权线也照做），身体下压额度
    ///      放宽到 MaxLift、这只脚按"低处地面 + 站立踝高"的绝对位置伸腿去够，另一只脚用 +shift 屈膝钉在原地；
    ///      权重不再被原版那对对称 Up 门（表情/蹲姿用）判掉，按 <see cref="LowReachTime"/> 平滑"吸"过去。
    ///      Drop 只写视觉偏移 DrawOffset.Y，不改 Position —— 游戏里"站在高处"的状态不变。
    /// 下压量本身仍然受 MaxLift / 脚踝位移的既有上限约束；只沉身体视觉偏移，不动 Position。
    /// </summary>
    public bool LowGround;

    /// <summary>低点模式下走路时身体下压可用的比例（相对 MaxDrop；0 = 一点不压，1 = 压到腿伸直前的极限）。</summary>
    public float LowWalkShare = 0.75f;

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

    public struct Foot
    {
        public bool Valid;
        public float GHeel, GToe;
        public float Span;
        public float Up;
        public float Speed;
        public float HipDy, HipDh, LegLen;
        public float Side;
    }

    public struct Input
    {
        public bool Eligible;
        public float SpeedWeight;
        public float Moving;
        public float GRoot;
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
        for (var f = 0; f < 2; f++)
        {
            Planted[f] = 0f; Follow[f] = 0f; Level[f] = 0f; LevelRaw[f] = 0f;
            Off[f] = 0f; OffV[f] = 0f; PitchS[f] = 0f; PitchV[f] = 0f;
            SideS[f] = 0f; SideV[f] = 0f; Started[f] = false;
            LowHold[f] = false; DeepHold[f] = false;
        }
    }

    /// <summary>一只脚相对根节点地面要抬多少、要俯仰多少。</summary>
    public static void Ground(in Foot f, float gRoot, out float raise, out float pitch, bool lowGround = false, float lowDropMin = 0.35f)
    {
        raise = f.GHeel - gRoot;
        pitch = 0f;
        if (!(f.Span > 0.04f) || !float.IsFinite(f.GToe)) return;
        var rise = f.GToe - f.GHeel;
        var slopeMax = f.Span * MathF.Tan(MaxPitch) + 0.02f;
        if (MathF.Abs(rise) <= slopeMax) pitch = Math.Clamp(MathF.Atan2(rise, f.Span), -MaxPitch, MaxPitch);
        else if (rise > 0f) raise = f.GToe - gRoot;
        else if (lowGround)
        {
            var toeBelow = f.GToe - gRoot;
            var heelNearPlane = f.GHeel - gRoot > -0.10f;
            // 深低点接管：脚跟还在根平面附近（围栏/台阶边），脚趾却探到明显更低的平台。
            // 这时把**整个脚**的落点交给脚趾的低点（与上行台阶"用趾高点"完全对称），
            // 不再只做 25° 点脚尖 —— 否则脚跟射线一直命中围栏沿，脚永远只在原地小幅俯仰。
            // 只对深落差（超过 lowDropMin，约 MaxDrop）启用，普通楼梯边沿仍保持脚跟支撑。
            if (heelNearPlane && toeBelow < -lowDropMin)
            {
                raise = toeBelow;
                pitch = 0f;
            }
            else pitch = -MaxPitch;
        }
    }

    public void Update(in Input inp, out Output o)
    {
        o = default;
        var dt = Math.Clamp(float.IsFinite(inp.Dt) ? inp.Dt : 1f / 60f, 1e-4f, 0.25f);
        var rk = float.IsFinite(Response) ? Math.Clamp(Response, 0.25f, 4f) : 1f;
        var mv = inp.Eligible && float.IsFinite(inp.Moving) ? Math.Clamp(inp.Moving, 0f, 1f) : 0f;
        var wTarget = inp.Eligible ? Math.Clamp(MathF.Max(inp.SpeedWeight, mv), 0f, 1f) : 0f;
        W = LegIk.Approach(W, wTarget, dt * rk / WeightTime);
        var omegaL0 = 4.74f * rk / (LevelSettle + (LevelSettleMoving - LevelSettle) * mv);
        var omegaP = 4.74f * rk / (PitchSettle + (PitchSettleMoving - PitchSettle) * mv);
        var plantTime = (PlantTime + (PlantTimeMoving - PlantTime) * mv) / rk;
        var dRoot = float.IsFinite(RootRaw) && float.IsFinite(inp.GRoot) ? inp.GRoot - RootRaw : 0f;
        if (float.IsFinite(inp.GRoot)) RootRaw = inp.GRoot;
        Span<float> raise = stackalloc float[2];
        Span<float> pitch = stackalloc float[2];
        Span<bool> ok = stackalloc bool[2];
        Span<bool> low = stackalloc bool[2];    // 脚底地面低于根平面（低点脚）
        Span<bool> deep = stackalloc bool[2];   // 低得超过原版弃权线（1.5×MaxDrop）：悬空脚
        Span<float> upCorr = stackalloc float[2];
        var reachTime = Math.Clamp(float.IsFinite(LowReachTime) ? LowReachTime : 0.25f, 0.05f, 1.5f) / rk;
        for (var f = 0; f < 2; f++)
        {
            var ft = f == 0 ? inp.L : inp.R;
            ok[f] = ft.Valid && inp.Eligible && float.IsFinite(ft.GHeel) && float.IsFinite(inp.GRoot);
            raise[f] = 0f; pitch[f] = 0f;
            if (ok[f]) Ground(ft, inp.GRoot, out raise[f], out pitch[f], LowGround, inp.MaxDrop);
            // 低点 / 深低点带滞回：进入阈值 -5 cm / -1.5×MaxDrop，退出阈值 -2 cm / -1.15×MaxDrop。
            // 没有这个死区，脚在台阶/平台边沿轻微起伏时 deep 会逐帧翻转，Drop 目标就在 0 与最低点之间抽。
            var wasLow = LowHold[f];
            var wasDeep = DeepHold[f];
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
            upCorr[f] = low[f] && mv < 0.05f && legW > 0f ? -ft.Up * legW : 0f;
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
                        var footFast = float.IsFinite(ft.Speed) ? LegIk.SmoothStep(StanceSlow, StanceFast, MathF.Abs(ft.Speed)) : 0f;
                        var lifted = LegIk.SmoothStep(0.12f, 0.30f, ft.Up);
                        gate = 1f - (deep[f] ? 0.70f : 0.85f) * footFast * lifted * mv;
                    }
                    plantedTarget = standLow * gate;
                    followTarget = standLow * gate;
                }
                else
                {
                    var stand = (1f - LegIk.SmoothStep(0.10f, 0.18f, ft.Up)) * (1f - LegIk.SmoothStep(0.10f, 0.18f, -ft.Up));
                    var walk = (float.IsFinite(ft.Speed) ? 1f - LegIk.SmoothStep(StanceSlow, StanceFast, ft.Speed) : stand)
                               * (1f - LegIk.SmoothStep(0.25f, 0.4f, MathF.Abs(ft.Up)));
                    plantedTarget = stand + (walk - stand) * mv;
                    followTarget = stand + (1f - stand) * mv;
                }
                // 原版的"太深就放弃接管"对 deep 脚改为由它自己伸腿去够（落点由 LegIk 夹到可达范围）
                var rel = (Started[f] ? Level[f] - inp.GRoot : raise[f]) - inp.X;
                if (rel > inp.MaxLift || (rel < -1.5f * inp.MaxDrop && !deep[f])) { plantedTarget = 0f; followTarget = 0f; }
            }
            var ftTime = deep[f] ? reachTime : plantTime;
            Planted[f] = LegIk.Approach(Planted[f], plantedTarget, dt / ftTime);
            Follow[f] = LegIk.Approach(Follow[f], followTarget, dt / ftTime);
            if (ok[f])
            {
                var level = inp.GRoot + raise[f];
                var side = float.IsFinite(ft.Side) && inp.Roll > 0f ? Math.Clamp(ft.Side, -SideMax, SideMax) : 0f;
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
                    if (MathF.Abs(d) > LevelJump && MathF.Abs(d - dRoot) > LevelJump) Off[f] -= d;
                    var omegaL = omegaL0;
                    if (mv > 0f)
                    {
                        var fast = float.IsFinite(ft.Speed) ? LegIk.SmoothStep(0.5f, 3.0f, ft.Speed) : 1f;
                        var settle = (LevelSettle + (LevelSettleMoving * (0.35f + 0.65f * fast) - LevelSettle) * mv) / rk;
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

        var dropTarget = 0f;
        float minRel = float.PositiveInfinity, maxRel = float.NegativeInfinity;
        float minRelGround = float.PositiveInfinity;   // 不含台阶平滑量 X：只看"脚底地面相对根地面"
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

        var walkTarget = 0f;
        // 低点模式：身体下压额度从 MaxDrop 放宽到 MaxLift（≈0.65 腿长）——
        // 站在围栏/台阶上用一只脚悬空去够下面平台时，身体要能沉到让这条腿够得着的高度；
        // 留在原平面那只脚的 +shift 补偿（抬踝屈膝）正好以 MaxLift 为上限，两者同一把尺。
        var dropCap = LowGround ? MathF.Max(inp.MaxDrop, inp.MaxLift) : inp.MaxDrop;
        if (mv > 0f)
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
            var share = LowGround
                ? Math.Clamp(float.IsFinite(LowWalkShare) ? LowWalkShare : 0.75f, 0f, 1f)
                : WalkDropShare;
            // 走路时也用同一把尺 dropCap；以前锁死在 MaxDrop×share，低点模式下走动最多只能沉 0.34 m，
            // 腿够不到下方平台，看起来就是"走动时低点判定没生效"。
            walkTarget = Math.Clamp(MathF.Min(0f, walkTarget), -dropCap * share, 0f);
        }
        if (any || mv > 0f)
        {
            var reach = any ? Math.Clamp(MathF.Min(0f, minRel), -dropCap, 0f) : 0f;
            var seenUnder = float.IsFinite(inp.GRootSeen) && float.IsFinite(inp.GRoot)
                ? Math.Clamp(inp.GRootSeen - inp.GRoot, -SeenUnderMax, 0f) : 0f;
            // 原版：至少一只脚还踩在根平面附近才肯把身体往下沉（maxRel - seenUnder > -5 cm）。
            // 低点模式额外允许：有踩实的脚其**地面本身**低于根地面（minRelGround < 0）就沉。
            // 注意不能把 X 去掉来算 reach —— 下台阶那一下 Position.Y 已经落到位、只是台阶平滑暂时把画面
            // 拉高（X>0），此时地面相对根地面并不低（minRelGround≈0），不能让 Drop 与 X 叠成双重下压；
            // 而踩上台阶的瞬间（X<0，后脚地面暂时更低）reach 用 rel（含 X）正好为 0，也不会多沉。
            var standGate = any && (maxRel - seenUnder > -0.05f || (LowGround && minRelGround < -0.005f));
            dropTarget = ((standGate ? reach : 0f) * (1f - mv) + walkTarget * mv) * W;
        }
        LegIk.Spring(ref Drop, ref DropV, dropTarget, 4.74f * rk / DropSettle, dt);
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
                var lo = -inp.MaxDrop * 1.5f;
                if (deep[f])
                {
                    var legLen = f == 0 ? inp.L.LegLen : inp.R.LegLen;
                    if (!(legLen > 0.05f) || !float.IsFinite(legLen)) legLen = inp.MaxDrop * 2.5f;
                    lo = -MathF.Max(inp.MaxDrop * 1.5f, legLen * 1.1f);
                }
                shift = Math.Clamp(Level[f] - inp.GRoot - inp.Applied + upCorr[f], lo, inp.MaxLift) * w;
                p = PitchS[f] * w;
                r = Math.Clamp(SideS[f] * Math.Clamp(inp.Roll, 0f, 1f) * w, -MathF.Tan(MaxRoll), MathF.Tan(MaxRoll));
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
}
