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
    public readonly float[] Planted = new float[2];
    public readonly float[] Follow = new float[2];
    public readonly float[] Level = new float[2];
    public readonly float[] LevelRaw = new float[2], Off = new float[2], OffV = new float[2];
    public readonly float[] PitchS = new float[2], PitchV = new float[2];
    public readonly float[] SideS = new float[2], SideV = new float[2];
    public readonly bool[] Started = new bool[2];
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
        }
    }

    /// <summary>一只脚相对根节点地面要抬多少、要俯仰多少。</summary>
    public static void Ground(in Foot f, float gRoot, out float raise, out float pitch)
    {
        raise = f.GHeel - gRoot;
        pitch = 0f;
        if (!(f.Span > 0.04f) || !float.IsFinite(f.GToe)) return;
        var rise = f.GToe - f.GHeel;
        var slopeMax = f.Span * MathF.Tan(MaxPitch) + 0.02f;
        if (MathF.Abs(rise) <= slopeMax) pitch = Math.Clamp(MathF.Atan2(rise, f.Span), -MaxPitch, MaxPitch);
        else if (rise > 0f) raise = f.GToe - gRoot;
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
        for (var f = 0; f < 2; f++)
        {
            var ft = f == 0 ? inp.L : inp.R;
            ok[f] = ft.Valid && inp.Eligible && float.IsFinite(ft.GHeel) && float.IsFinite(inp.GRoot);
            raise[f] = 0f; pitch[f] = 0f;
            if (ok[f]) Ground(ft, inp.GRoot, out raise[f], out pitch[f]);
            var plantedTarget = 0f;
            var followTarget = 0f;
            if (ok[f])
            {
                var stand = (1f - LegIk.SmoothStep(0.10f, 0.18f, ft.Up)) * (1f - LegIk.SmoothStep(0.10f, 0.18f, -ft.Up));
                var walk = (float.IsFinite(ft.Speed) ? 1f - LegIk.SmoothStep(StanceSlow, StanceFast, ft.Speed) : stand)
                           * (1f - LegIk.SmoothStep(0.25f, 0.4f, MathF.Abs(ft.Up)));
                plantedTarget = stand + (walk - stand) * mv;
                followTarget = stand + (1f - stand) * mv;
                var rel = (Started[f] ? Level[f] - inp.GRoot : raise[f]) - inp.X;
                if (rel > inp.MaxLift || rel < -1.5f * inp.MaxDrop) { plantedTarget = 0f; followTarget = 0f; }
            }
            Planted[f] = LegIk.Approach(Planted[f], plantedTarget, dt / plantTime);
            Follow[f] = LegIk.Approach(Follow[f], followTarget, dt / plantTime);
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
        var any = false;
        for (var f = 0; f < 2; f++)
        {
            if (!ok[f] || !Started[f]) continue;
            var rel = Level[f] - inp.GRoot - inp.X;
            maxRel = MathF.Max(maxRel, rel);
            if (Planted[f] < 0.5f) continue;
            minRel = MathF.Min(minRel, rel);
            any = true;
        }

        var walkTarget = 0f;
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
            walkTarget = Math.Clamp(MathF.Min(0f, walkTarget), -inp.MaxDrop * WalkDropShare, 0f);
        }

        if (any || mv > 0f)
        {
            var reach = any ? Math.Clamp(MathF.Min(0f, minRel), -inp.MaxDrop, 0f) : 0f;
            var seenUnder = float.IsFinite(inp.GRootSeen) && float.IsFinite(inp.GRoot)
                ? Math.Clamp(inp.GRootSeen - inp.GRoot, -SeenUnderMax, 0f) : 0f;
            dropTarget = ((any && maxRel - seenUnder > -0.05f ? reach : 0f) * (1f - mv) + walkTarget * mv) * W;
        }
        LegIk.Spring(ref Drop, ref DropV, dropTarget, 4.74f * rk / DropSettle, dt);
        Drop = Math.Clamp(Drop, -inp.MaxDrop, 0f);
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
                shift = Math.Clamp(Level[f] - inp.GRoot - inp.Applied, -inp.MaxDrop * 1.5f, inp.MaxLift) * w;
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
