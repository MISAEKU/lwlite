using System;
using System.Numerics;

namespace Slk.Character;

/// <summary>
/// Kinesis 的「精确踩台阶」核心层，按行移植（Kinesis Runtime/StairFoot.cs、StepState.cs、MotionMath.cs、TerrainPose.cs 组合段）。
///
/// 它解决的是 Slk 之前完全没做的那一半：
///   1) <see cref="StepState"/>：角色 Position.Y 在楼梯上是**一阶一阶跳**的，游戏自己的动画高度也跟着跳。
///      这里沿移动方向前后各取 4 个对称采样（共 8 个）判断是不是「连续台阶剖面（profile）」或「正在飞越一段楼梯（flight）」，
///      拟合出坡度/台阶边沿/踏面间距，输出一个姿势层垂直偏移 <c>X</c>，把身体的跳变抹平成平滑爬升；
///   2) <see cref="StairFoot"/>：每只脚单独维护一个「已经踩实的世界锚点 + 踏面高度 level」。
///      脚垫贴地（pad 小）且踏面在腿可达范围内 → 钉住（pinned）：脚的目标高度锁死在真实踏面 level 上，
///      同时允许最多 4.2 cm×体型 的水平牵引把脚拉回锚点；脚抬起时（pad 大）用**前方探针预测下一级踏面**，
///      在摆动期间按进度把脚提前抬到下一级踏面之上，落下去正好踩在踏面而不是台阶立面或半空；
///      上升时还用 rise 前馈把「身体刚跳上去的高度」从局部弹簧里扣掉，保证钉住的脚在世界空间不动。
///   3) <see cref="TerrainPose"/> 的组合方式：Shift = stair + pelvis + Drop*grounded*(1-flight)，
///      每只脚的垂直修正再和 StairFoot 的输出按权重混合，并乘上 grounded（脚垫离地淡出）。
///
/// 与 Kinesis 的唯一差别：步态的 Rate/Phase/左右脚垫高（pad）来自 Kinesis 自己的动作混合器；
/// Slk 是直接钩游戏动画，所以用 <see cref="GaitClock"/> 从「脚踝相对自己脚下地面的高度」反推。
/// </summary>
internal static class StairMath
{
    public static float Unit(float x) => Math.Clamp(x, 0f, 1f);
    public static float Ease(float x) { x = Unit(x); return x * x * (3f - 2f * x); }
    public static float Damp(float dt, float time) => 1f - MathF.Exp(-dt / time);
    public static float Frac(float x) => x - MathF.Floor(x);
    public static float PhaseError(float a, float b) => Frac(a - b + 0.5f) - 0.5f;
    public static Vector3 XZ(Vector2 axis) => new(axis.X, 0f, axis.Y);
    public static Vector2 Horizontal(Vector3 v) => new(v.X, v.Z);
    public static Vector2 Limit(Vector2 v, float max)
    {
        var n = v.LengthSquared();
        if (!float.IsFinite(n)) return default;
        return n > max * max ? v * (max / MathF.Sqrt(n)) : v;
    }
}

/// <summary>台阶层实时调参（默认值 = Kinesis 写死常量）。由 FootIk.Configure 每帧写入。</summary>
internal static class StairTune
{
    /// <summary>台阶路径允许的最大单帧高度变化 / 目标偏移上限（米）。Kinesis TerrainOptions.MaxStep = 0.75。</summary>
    public static float MaxStep = 0.75f;
    /// <summary>台阶路径垂直偏移弹簧的稳定时间（秒）。Kinesis TerrainOptions.Settle = 0.25。</summary>
    public static float Settle = 0.25f;
    /// <summary>路径剖面重扫的最小间隔（秒）。Kinesis StepState 写死 .105。</summary>
    public static float ScanInterval = 0.105f;
    /// <summary>踩实判定：脚垫高度低于此值才允许钉住踏面（米）。Kinesis StairFoot 写死 .021。</summary>
    public static float PinPad = 0.021f;
    /// <summary>摆动判定：脚垫高度高于此值才进入抬脚/预测分支（米）。Kinesis 写死 .012。</summary>
    public static float SwingPad = 0.012f;
    /// <summary>抬脚复位阈值：脚垫高过此值视为已经离地，重置预测（米）。Kinesis 写死 .046。</summary>
    public static float LiftPad = 0.046f;
    /// <summary>grounded 淡出起点（米）：脚垫高于此开始减小落脚权重。Kinesis TerrainPose 写死 .028。</summary>
    public static float GroundLo = 0.028f;
    /// <summary>grounded 淡出终点（米）：脚垫高于此完全视为腾空。Kinesis 写死 .105。</summary>
    public static float GroundHi = 0.105f;
    /// <summary>钉住时世界锚点允许的最大水平牵引（米，再乘体型）。Kinesis 写死 .042。</summary>
    public static float AnchorLimit = 0.042f;
    /// <summary>爬坡时骨盆下沉弹簧的稳定时间（秒）。Kinesis TerrainPose 写死 .17。</summary>
    public static float PelvisTime = 0.17f;
    /// <summary>爬坡时骨盆下沉量 = 此系数 × 腿长（Kinesis 写死 .034，带负号）。</summary>
    public static float PelvisClear = 0.034f;
    /// <summary>走路步态周期缺省值（秒/整周期，同一只脚两次落地间隔）。Kinesis 名义值 64/60。</summary>
    public static float WalkPeriod = 64f / 60f;
    /// <summary>跑步步态周期缺省值（秒/整周期）。Kinesis 名义值 40/60。</summary>
    public static float RunPeriod = 40f / 60f;
}

internal readonly record struct TerrainHit(float Height, Vector3 Normal);

internal interface ITerrainProbe
{
    TerrainHit Sample(int point, Vector3 at, float rootY, float agreement);
}

internal struct TerrainOptions
{
    public bool Ik, Walk, Stairs;
    public float MaxStep, Settle;
}

internal readonly record struct TerrainGait(Vector2 Near, float Left, float Right, float Rate, float Phase, bool Stride);

/// <summary>
/// 从游戏动画反推步态：左右脚垫高（脚踝高出自己脚下地面的距离）、步频、相位。
/// Kinesis 的这些量来自它自己的动作混合器（Support.Pose.LeftHeight/RightHeight、Basis.Rate/Phase）；
/// Slk 直接钩游戏动画，只能从姿势里量：脚踝世界高度 - (脚底地面 + 站立踝高)。
/// </summary>
internal sealed class GaitClock
{
    private readonly float[] pad = { float.NaN, float.NaN };
    private readonly bool[] lifted = new bool[2];
    private readonly float[] lastLand = { float.NaN, float.NaN };
    private float t, period, phase;
    private bool seeded;

    public TerrainGait Current;
    public float MinPad => float.IsFinite(pad[0]) && float.IsFinite(pad[1]) ? MathF.Min(pad[0], pad[1]) : float.NaN;

    public void Reset()
    {
        pad[0] = pad[1] = float.NaN;
        lifted[0] = lifted[1] = false;
        lastLand[0] = lastLand[1] = float.NaN;
        t = 0f; period = 0f; phase = 0f; seeded = false;
        Current = default;
    }

    public TerrainGait Update(float left, float right, Vector2 near, float speed, bool walking, float moving, float dt)
    {
        pad[0] = left; pad[1] = right;
        t += dt;
        var stride = walking && moving > 0.05f && float.IsFinite(left) && float.IsFinite(right);
        if (!stride)
        {
            lifted[0] = lifted[1] = false;
            lastLand[0] = lastLand[1] = float.NaN;
            Current = new TerrainGait(near, left, right, 0f, phase, false);
            return Current;
        }
        if (!seeded || period <= 0f)
        {
            period = speed < 3.2f ? StairTune.WalkPeriod : StairTune.RunPeriod;
            seeded = true;
        }
        for (var f = 0; f < 2; f++)
        {
            var p = pad[f];
            if (!lifted[f])
            {
                if (p > StairTune.LiftPad) lifted[f] = true;
            }
            else if (p < 0.015f)
            {
                lifted[f] = false;
                if (float.IsFinite(lastLand[f]))
                {
                    var iv = t - lastLand[f];
                    if (iv > 0.15f && iv < 3.0f)
                        period += (iv - period) * StairMath.Damp(dt, 0.25f);
                }
                lastLand[f] = t;
                var want = f == 0 ? 0f : 0.5f;
                phase = StairMath.Frac(phase + 0.5f * StairMath.PhaseError(want, phase));
            }
        }
        var rate = 1f / MathF.Max(period, 0.15f);
        phase = StairMath.Frac(phase + rate * dt);
        Current = new TerrainGait(near, left, right, rate, phase, true);
        return Current;
    }
}

/// <summary>
/// Kinesis StepState 的移植：沿移动方向前后 8 点剖面 → 识别连续台阶（profile）/ 飞越楼梯（flight），
/// 输出姿势层垂直偏移 X（把 Position.Y 的逐级跳变抹平）。逐行对照 Kinesis Runtime/StepState.cs。
/// </summary>
internal sealed class StepState
{
    private Vector3 last, at, fitAt;
    private Vector2 axis, scanAxis;
    private float external, velocity, age, scanAge, still, travel, interval, meanSpacing;
    private float edgeY, edgeX, edgeRise, lastCentre, lastEdgeX;
    private float fitY, fitSlope, profileAge, offset;
    private int streak;
    private bool ready, flight, observed, profile, breakSeen, platform;

    public float Weight { get; private set; }
    public int Steps { get; private set; }
    public Vector2 Direction => axis;
    public float Slope { get; private set; }
    public int Scans { get; private set; }
    public bool Fitted => profile || flight;
    public float X => offset;

    public void Reset()
    {
        ready = flight = profile = observed = breakSeen = platform = false;
        velocity = Weight = Slope = offset = travel = interval = meanSpacing = still = 0f;
        axis = scanAxis = default;
        streak = 0;
        age = profileAge = 2f;
        scanAge = 1f;
    }

    private void Probe(ITerrainProbe probe, Vector3 p, float limit)
    {
        at = p; scanAxis = axis; scanAge = 0f; Scans++;
        Span<float> levels = stackalloc float[8];
        int n = 0, flat = 0, risers = 0, sign = 0;
        float sum = 0f, cross = 0f, span = 0f, prev = 0f;
        for (var j = 0; j < 8; j++)
        {
            var x = (j - 3.5f) * 0.16f;
            var y = probe.Sample(5 + j, p + StairMath.XZ(axis * x), p.Y, 0.008f).Height - p.Y;
            if (!float.IsFinite(y) || MathF.Abs(y) > 0.68f) return;
            if (j > 0)
            {
                var dy = y - prev;
                if (MathF.Abs(dy) < 0.022f) flat++;
                else if (MathF.Abs(dy) > 0.047f)
                {
                    if (MathF.Abs(dy) > limit || sign != 0 && Math.Sign(dy) != sign) return;
                    sign = Math.Sign(dy);
                    risers++;
                }
            }
            levels[n++] = prev = y;
            sum += y; cross += y * x; span += x * x;
        }
        platform = MathF.Abs(levels[5]) < 0.022f && MathF.Abs(levels[6]) < 0.022f && MathF.Abs(levels[7]) < 0.022f;
        if (platform) profile = false;
        // 墙、孤立路缘、连续斜坡或缺口都不算楼梯段。
        var slope = cross / span;
        var mean = sum / n;
        if (flat < 2 || risers < 2 || MathF.Abs(slope) is < 0.115f or > 1.12f || MathF.Abs(mean) > 0.215f) return;
        for (var j = 0; j < n; j++)
            if (MathF.Abs(levels[j] - mean - slope * ((j - 3.5f) * 0.16f)) > 0.205f) return;
        fitAt = p; fitY = p.Y + mean; fitSlope = slope; profileAge = 0f; profile = true;
    }

    private void Edge(float rise, float startY, float dx)
    {
        // 把跨几帧分摊的上升合并起来；用两段立面之间的距离（而不是经过的帧数）估坡度。
        if (streak == 0 || Math.Sign(rise) != Math.Sign(edgeRise) || dx > 0.18f && profile)
        {
            lastCentre = edgeY + edgeRise * 0.5f;
            lastEdgeX = edgeX;
            edgeX = travel - dx * 0.5f;
            edgeY = startY;
            edgeRise = rise;
            interval = edgeX - lastEdgeX;
            flight = observed && age < 0.78f && interval is > 0.105f and < 1.45f &&
                     Math.Sign(rise) == Math.Sign(edgeY - lastCentre);
            // 量到的踏面长度被一帧的位移量化了，用相邻间距平均来兜底。
            if (!flight) meanSpacing = 0f;
            else meanSpacing = meanSpacing > 0f ? meanSpacing + 0.26f * (interval - meanSpacing) : interval;
            observed = true; Steps++; streak = 1;
        }
        else
        {
            edgeRise += rise; edgeX += dx * 0.5f; interval = edgeX - lastEdgeX; streak++;
        }
        if (streak <= 3) { age = 0f; breakSeen = true; }
        else flight = false;
    }

    public float Update(Vector3 p, float baseY, float dt, TerrainOptions opt, ITerrainProbe probe, in TerrainGait gait)
    {
        var d = p - last;
        var dy = d.Y;
        var dx = StairMath.Horizontal(d).Length();
        var db = baseY - external;
        var before = last;
        last = p;
        external = baseY;
        if (!ready || !opt.Stairs || dx > MathF.Max(1.25f, dt * 14f) || MathF.Abs(dy) > opt.MaxStep ||
            MathF.Abs(dy) > 0.025f && MathF.Abs(db + dy) < 0.018f)
        { Reset(); ready = opt.Stairs; return 0f; }
        age += dt; profileAge += dt; scanAge += dt;
        still = dx < 0.0005f ? still + dt : 0f;
        travel += dx;
        if (dx > 0.0005f)
        {
            var dir = StairMath.Horizontal(d) / dx;
            if (gait.Near.LengthSquared() > 0.0005f && Vector2.Dot(Vector2.Normalize(gait.Near), dir) > 0.75f)
                dir = Vector2.Normalize(dir + 0.35f * Vector2.Normalize(gait.Near));
            if (Vector2.Dot(axis, dir) < 0.45f)
            {
                observed = flight = profile = platform = false;
                streak = 0; velocity = 0f; scanAge = 1f;
            }
            axis = dir;
            if (Vector2.Dot(axis, scanAxis) < 0.85f) profile = false;
            var threshold = profile || age < 0.38f ? 0.075f : 0.18f;
            if (opt.Ik && (scanAge >= StairTune.ScanInterval || StairMath.Horizontal(p - at).LengthSquared() >= threshold * threshold ||
                Vector2.Dot(axis, scanAxis) < 0.91f))
            {
                // 平地上便宜地往前看一眼；只有前方地形变了或刚上下台阶才做完整剖面。
                if (!profile && age > 0.38f && MathF.Abs(dy) < 0.025f)
                {
                    var front = probe.Sample(12, p + StairMath.XZ(axis * 0.56f), p.Y, 0.008f).Height;
                    if (!float.IsFinite(front) || MathF.Abs(front - p.Y) < 0.043f)
                    { at = p; scanAxis = axis; scanAge = 0f; }
                    else Probe(probe, p, opt.MaxStep);
                }
                else Probe(probe, p, opt.MaxStep);
            }
        }
        var ahead = Vector2.Dot(StairMath.Horizontal(p - fitAt), scanAxis);
        if (profileAge > 0.18f || MathF.Abs(ahead) > 0.27f || still > 0.10f) profile = false;
        // 低帧率下冲刺上坡一帧能升 10 cm 以上：只把超过实测坡度的那部分当成碰撞台阶。
        var followsGrade = profile && MathF.Abs(dy - dx * fitSlope) < MathF.Max(0.024f, dx * 0.1f);
        // 一帧跨过一级或多级台阶时，漏掉的上升同样有信息量，两种情况都保持连续。
        if (profile && !platform && Weight > 0.7f && dx > 0.12f && MathF.Abs(dy) < 0.003f && MathF.Abs(fitSlope * dx) > 0.05f)
        { breakSeen = true; age = 0f; }
        if (MathF.Abs(dy) > 0.025f && (!followsGrade || breakSeen && age < 0.55f) && (MathF.Abs(dy) > 0.61f * dx || MathF.Abs(dy) > 0.078f))
            Edge(dy, before.Y, dx);
        else streak = 0;

        if (age > 0.62f || travel - edgeX > interval * 1.32f + 0.055f || still > 0.12f) flight = false;
        if (age > 0.55f) breakSeen = false;
        float target = 0f, grade = 0f;
        if (platform && scanAge < 0.14f && MathF.Abs(p.Y - at.Y) < 0.02f)
        { target = grade = 0f; }
        else if (profile)
        {
            target = fitY + ahead * fitSlope - p.Y;
            grade = fitSlope;
        }
        else if (flight)
        {
            var spacing = streak > 1 ? interval : meanSpacing;
            grade = Math.Clamp((edgeY + edgeRise * 0.5f - lastCentre) / spacing, -1.1f, 1.1f);
            // 没有前方几何时停在立面之后一点，给落地留刹车余量。
            var reserve = edgeRise < 0 && opt.Ik && opt.Walk ? 0.22f : 0.39f;
            target = edgeY + edgeRise * reserve + grade * (travel - edgeX) - p.Y;
            var exit = StairMath.Ease(((travel - edgeX) / spacing - 0.95f) / 0.39f);
            target *= 1f - exit; grade *= 1f - exit;
        }
        // 可见踏面下的平滑碰撞斜坡不做垂直修正；脚层仍可用各自的踏面高度。
        var use = Fitted && still < 0.085f ? 1f : 0f;
        Weight += Math.Clamp(use - Weight, -dt / 0.17f, dt / 0.105f);
        Slope += ((use > 0f ? grade : 0f) - Slope) * StairMath.Damp(dt, 0.064f);
        if (!breakSeen || streak > 3 && !profile)
        {
            if (MathF.Abs(offset) < 0.0002f) { offset = velocity = 0f; return 0f; }
            target = grade = 0f; dy = 0f;
        }
        if (still > 0.045f) { target = grade = 0f; }
        var bound = MathF.Min(0.32f, opt.MaxStep);
        target = Math.Clamp(target, -bound, bound);
        // 在移动参考系里积分：先精确扣掉垂直跳变，再按拟合坡度推进，最后只对残差做弹簧。
        var rate = grade * dx / dt;
        if (grade == 0f && target == 0f && (offset - dy) * velocity < 0f)
        {
            // 落地前刹车，不回弹到地板。
            var top = MathF.Abs(offset - dy) * 4.74f / opt.Settle;
            velocity = Math.Clamp(velocity, -top, top);
        }
        offset += rate * dt - dy; velocity -= rate;
        // 剖面消失后，已经走过预测的下一级边沿就慢慢把剩余提前量收回去。
        var unwind = !profile && !platform && observed && offset * edgeRise > 0f &&
                     travel - edgeX > meanSpacing && MathF.Abs(grade) < 0.025f;
        var settle = unwind ? MathF.Max(0.43f, opt.Settle) : opt.Settle;
        LegIk.Spring(ref offset, ref velocity, target, 4.74f / settle, dt);
        velocity += rate;
        offset = Math.Clamp(offset, -opt.MaxStep, opt.MaxStep);
        if (MathF.Abs(offset) < 0.0001f && MathF.Abs(velocity) < 0.002f && grade == 0f) offset = velocity = 0f;
        return offset;
    }
}

/// <summary>
/// Kinesis StairFoot 的移植：每只脚单独把脚钉在真实踏面上、并预测下一级踏面。
/// 逐行对照 Kinesis Runtime/StairFoot.cs。
/// </summary>
internal sealed class StairFoot
{
    private Vector2 anchor, planar;
    private float lastBody;
    private float level, age, liftTime, shift, rate, baseHeight, anticipated;
    private bool ready, pinned, retired, landed, forecast;

    public int Plants { get; private set; }
    public int Predictions { get; private set; }
    public float Weight { get; private set; }
    public bool Pinned => pinned;
    public float Level => level;

    public void Reset()
    {
        ready = pinned = retired = landed = forecast = false;
        age = liftTime = shift = rate = Weight = 0f;
        planar = default;
    }

    public Vector3 Solve(int f, Vector3 p, Vector3 ankle, Vector3 toe, Vector3 hip, float scale,
        in FootPlan.Foot sample, StepState path, float body, float dt, in TerrainGait gait, ITerrainProbe probe)
    {
        var pad = f == 0 ? gait.Left : gait.Right;
        var enabled = gait.Stride && path.Weight > 0.001f && float.IsFinite(pad) &&
                      gait.Rate is > 0.15f and < 6f && sample.Valid && float.IsFinite(sample.GHeel);
        if (!enabled)
        {
            Weight = MathF.Max(0f, Weight - dt / 0.09f);
            pinned = forecast = false;
            if (Weight <= 0f) { Reset(); return default; }
            return new Vector3(planar.X, shift, planar.Y);
        }
        Weight += Math.Clamp(path.Weight - Weight, -dt / 0.10f, dt / 0.075f);
        var centre = StairMath.Horizontal(Vector3.Lerp(ankle, toe, 0.47f));
        var root = StairMath.Horizontal(p);
        var direction = path.Direction;
        var tread = sample.GHeel;
        if (float.IsFinite(sample.GToe) && MathF.Abs(sample.GToe - sample.GHeel) < 0.24f)
        {
            // 脚掌横跨立面时取更高的那个面。
            tread = MathF.Max(sample.GHeel, sample.GToe);
        }
        var rise = ready ? p.Y + body - lastBody : 0f;
        lastBody = p.Y + body;
        var reach = sample.LegLen * 0.997f;
        var room = MathF.Sqrt(MathF.Max(0f, reach * reach - StairMath.Horizontal(hip - ankle).LengthSquared()));
        var low = MathF.Max(-0.21f * scale, MathF.Min(0f, hip.Y - ankle.Y - room));
        var needed = tread - lastBody;
        if (!ready)
        {
            level = baseHeight = tread;
            shift = rate = 0f; ready = true;
        }
        var period = 1f / gait.Rate;
        if (pad > StairTune.LiftPad)
        {
            pinned = retired = false;
            if (landed) { baseHeight = level; landed = false; liftTime = 0f; forecast = false; }
        }
        var gap = Vector2.Distance(anchor, centre);
        if (pinned && (level - lastBody < low - 0.045f * scale || level - lastBody > 0.245f * scale ||
                       gap > 0.16f * scale || age > 0.62f * period || MathF.Abs(level - p.Y) > 0.42f * scale))
        { pinned = false; retired = true; }
        if (!pinned && !retired && pad < StairTune.PinPad && needed >= low - 0.042f * scale &&
            needed < 0.275f * scale && MathF.Abs(tread - p.Y) < 0.42f * scale)
        {
            anchor = centre; level = tread; pinned = landed = true; age = 0f; gap = 0f; Plants++;
        }
        age += dt;
        var target = tread;
        var clear = 0f;
        Vector2 aim = default;
        if (pinned)
        {
            target = level;
            var trust = 1f - StairMath.Ease((gap / scale - 0.066f) / 0.094f);
            aim = StairMath.Limit(anchor - centre, StairTune.AnchorLimit * scale) * trust;
        }
        else if (pad > StairTune.SwingPad)
        {
            liftTime += dt;
            var phase = StairMath.Frac((f == 0 ? 0f : 0.5f) - gait.Phase);
            var seconds = Math.Clamp(phase * period - 0.10f * period, 0.035f, 0.27f);
            var progress = StairMath.Unit(liftTime / (period * 0.48f));
            var speed = gait.Near.Length() / 0.12f;
            var lateral = Vector2.Dot(centre - root, new Vector2(direction.Y, -direction.X));
            var advance = Math.Clamp((seconds + 0.075f) * speed, 0.13f * scale, 0.56f * scale);
            var future = direction * advance + new Vector2(direction.Y, -direction.X) * Math.Clamp(lateral, -0.2f, 0.2f);
            var next = probe.Sample(13 + f, p + StairMath.XZ(future), p.Y, 0.008f).Height;
            if (float.IsFinite(next) && MathF.Abs(next - p.Y) < 0.4f * scale)
            {
                if (!forecast) { anticipated = next; forecast = true; }
                else anticipated += (next - anticipated) * StairMath.Damp(dt, 0.055f);
                Predictions++;
            }
            if (forecast)
            {
                var start = Math.Clamp(baseHeight, p.Y - 0.31f * scale, p.Y + 0.31f * scale);
                var t = StairMath.Ease(anticipated >= start ? progress * 1.55f : (progress - 0.19f) * 1.18f);
                var planned = start + (anticipated - start) * t;
                var follow = StairMath.Ease((pad - StairTune.SwingPad) / 0.038f) * (1f - StairMath.Ease((progress - 0.63f) / 0.37f));
                target = tread + (MathF.Max(planned, tread) - tread) * follow;
                clear = MathF.Min(0.038f * scale, MathF.Abs(anticipated - start) * 0.22f) * follow;
            }
        }
        // 把轴向可达范围夹住之后再把预测转成关节目标。
        var wanted = target - p.Y - body + clear - (pinned ? MathF.Max(0f, pad) * scale : 0f);
        if (!pinned)
        {
            // 保留原动画摆腿弧线的大部分；下降时上一级落点可能已经远在髋后，要提早淡出并去够下一级。
            var swing = StairMath.Ease((pad - StairTune.SwingPad) / 0.075f);
            var lead = Vector2.Dot(centre - root, direction);
            var expected = Math.Clamp(path.Slope * lead, -0.145f * scale, 0.155f * scale);
            var trajectory = expected * 0.70f + clear;
            wanted += (trajectory - wanted) * swing;
            if (path.Slope < 0f && lead > 0.02f && shift > 0f)
                wanted = MathF.Min(wanted, trajectory);
        }
        wanted = Math.Clamp(wanted, low, 0.28f * scale);
        var previous = shift;
        // 钉住的目标固定在**世界空间**：如果把视觉爬升喂给局部弹簧，每次上升都会滞后，一步跨几级时更明显。
        var hold = pinned ? 1f : 1f - StairMath.Ease((pad - 0.005f) / 0.039f);
        shift -= rise * hold;
        LegIk.Spring(ref shift, ref rate, wanted, 4.74f / (pinned ? 0.048f : 0.094f), dt);
        var change = 3.2f * scale * dt + MathF.Abs(rise) * hold;
        shift = Math.Clamp(shift, previous - change, previous + change);
        shift = Math.Clamp(shift, low, 0.28f * scale);
        // 下坡时前脚如果超出腿的伸展极限，稍微收一点。
        var shortfall = Math.Clamp(low - needed, 0f, 0.12f * scale);
        if (!pinned && shortfall > 0f && path.Slope < -0.06f)
        {
            var forward = Vector2.Dot(centre - root, direction);
            aim -= direction * (shortfall * StairMath.Ease(forward / 0.29f));
        }
        planar += (aim - planar) * StairMath.Damp(dt, 0.034f);
        return new Vector3(planar.X, shift, planar.Y);
    }
}
