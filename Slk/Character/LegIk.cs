using System;
using System.Numerics;

namespace Slk.Character;

/// <summary>
/// 两骨腿部解析解（大腿 / 膝 / 踝）与四元数小工具。
///
/// 这份代码是原版 Lightwarden 的 <c>LegIk</c>（plugin/FootIkMath.cs，AGPL v3）按行移植的，
/// 唯一改动是命名空间与访问修饰符。数学一行都没动 —— 上一版自己写的解算器"腿拉直/抽筋"
/// 就是因为少了这里的极点约束（<c>back &lt; 0</c> 那段）和可达性钳制（<c>minR/maxR</c>）。
/// </summary>
internal static class LegIk
{
    /// <summary>把方向 a 转到方向 b 的最短旋转（零长度输入返回单位四元数）。</summary>
    public static Quaternion FromTo(Vector3 a, Vector3 b)
    {
        var la = a.Length();
        var lb = b.Length();
        if (!(la > 1e-9f) || !(lb > 1e-9f)) return Quaternion.Identity;
        a /= la;
        b /= lb;
        var d = Vector3.Dot(a, b);
        if (d > 0.9999995f) return Quaternion.Identity;
        if (d < -0.9999995f)
        {
            var axis = Vector3.Cross(MathF.Abs(a.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY, a);
            axis = Vector3.Normalize(axis);
            return new Quaternion(axis, 0f);
        }
        var c = Vector3.Cross(a, b);
        var s = MathF.Sqrt((1f + d) * 2f);
        return Quaternion.Normalize(new Quaternion(c / s, s * 0.5f));
    }

    // ── 开发版实时调参（默认 = 0.9.0.0 写死值；由 FootIk.Configure 每帧写入） ──
    /// <summary>软化解算的起始比例。</summary>
    public static float SoftFrom = 0.975f;
    /// <summary>可达上限比例（× 腿长）。原写死 0.9995。</summary>
    public static float MaxReachRatio = 0.9995f;
    /// <summary>最小可达余量（× 腿长）。原写死 0.002。</summary>
    public static float MinReachMargin = 0.002f;
    /// <summary>膝盖朝前偏置（× 大腿长）。原写死 0.15。</summary>
    public static float KneeForward = 0.15f;

    /// <summary>模型空间的两骨 IK：H=髋 K=膝 A=当前踝 T=目标踝 fwd=角色朝向。</summary>
    public static bool Solve(Vector3 H, Vector3 K, Vector3 A, Vector3 T, Vector3 fwd,
                             out Quaternion qThigh, out Quaternion qKnee, out Vector3 reached, out bool clamped, bool soft = false)
    {
        qThigh = Quaternion.Identity;
        qKnee = Quaternion.Identity;
        reached = A;
        clamped = false;
        var l1 = Vector3.Distance(H, K);
        var l2 = Vector3.Distance(K, A);
        if (!(l1 > 1e-4f) || !(l2 > 1e-4f) || !float.IsFinite(l1 + l2)) return false;
        var ah = A - H;
        var ahl = ah.Length();
        if (!(ahl > 1e-5f)) return false;
        var ahn = ah / ahl;
        var d = T - H;
        var dl = d.Length();
        var maxR = (l1 + l2) * Math.Clamp(MaxReachRatio, 0.9f, 0.99999f);
        var minR = MathF.Abs(l1 - l2) + Math.Clamp(MinReachMargin, 0f, 0.05f) * (l1 + l2);
        // 目标点含 NaN/Inf 时 dl 也是 NaN。原来下一句 !(dl > 1e-6f) 对 NaN 为真，会掉进
        // "目标跟髋重合"的兜底：踝被拉到离髋 minR（几毫米）处 → 整条腿折成一团吸附到身上。
        // 目标无效就该拒绝解算，而不是拿一个假的近点凑合。
        if (!float.IsFinite(dl)) return false;
        var softFrom = Math.Clamp(SoftFrom, 0.9f, 0.9995f);
        if (!(dl > 1e-6f)) { d = ahn; dl = 1f; T = H + ahn * minR; dl = minR; clamped = true; }
        else if (soft && dl > MathF.Max(softFrom * (l1 + l2), ahl) && MathF.Max(softFrom * (l1 + l2), ahl) < maxR - 1e-5f)
        {
            var s = MathF.Max(softFrom * (l1 + l2), ahl);
            var room = maxR - s;
            var eased = s + room * (1f - MathF.Exp(-(dl - s) / room));
            clamped = dl > maxR;
            T = H + d * (eased / dl); dl = eased;
        }
        else if (dl > maxR) { T = H + d * (maxR / dl); dl = maxR; clamped = true; }
        else if (dl < minR) { T = H + d * (minR / dl); dl = minR; clamped = true; }
        var a = (T - H) / dl;
        var kp = (K - H) - ahn * Vector3.Dot(K - H, ahn);
        var fp = fwd - ahn * Vector3.Dot(fwd, ahn);
        var fpl = fp.Length();
        if (fpl > 1e-4f)
        {
            var fpn = fp / fpl;
            var back = Vector3.Dot(kp, fpn);
            if (back < 0f) kp -= fpn * back;
            var need = Math.Clamp(KneeForward, 0f, 0.6f) * l1 - kp.Length();
            if (need > 0f) kp += fpn * need;
        }
        if (kp.Length() < 1e-4f) kp = Vector3.Cross(ahn, MathF.Abs(ahn.X) < 0.9f ? Vector3.UnitX : Vector3.UnitY);
        var b = Vector3.Transform(kp, FromTo(ahn, a));
        b -= a * Vector3.Dot(b, a);
        var bl = b.Length();
        if (!(bl > 1e-6f)) return false;
        b /= bl;
        var u = (l1 * l1 - l2 * l2 + dl * dl) / (2f * dl);
        var h = MathF.Sqrt(MathF.Max(l1 * l1 - u * u, 0f));
        var K2 = H + a * u + b * h;
        qThigh = FromTo(K - H, K2 - H);
        var A1 = H + Vector3.Transform(A - H, qThigh);
        qKnee = FromTo(A1 - K2, T - K2);
        reached = K2 + Vector3.Transform(A1 - K2, qKnee);
        if (!float.IsFinite(reached.X + reached.Y + reached.Z)) { qThigh = qKnee = Quaternion.Identity; reached = A; return false; }
        return true;
    }

    /// <summary>把沿 fwd（水平，模型空间）指向的脚俯仰 pitch 弧度所需的旋转（抬头为正）。</summary>
    public static Quaternion Pitch(Vector3 fwd, float pitch)
    {
        fwd.Y = 0f;
        var l = fwd.Length();
        if (!(l > 1e-5f) || !float.IsFinite(pitch) || MathF.Abs(pitch) < 1e-5f) return Quaternion.Identity;
        fwd /= l;
        return FromTo(fwd, fwd + Vector3.UnitY * MathF.Tan(pitch));
    }

    /// <summary>脚贴合地面所需的倾斜（俯仰 + 侧倾）。</summary>
    public static Quaternion Tilt(Vector3 fwd, float pitch, float side)
    {
        var p = Pitch(fwd, pitch);
        fwd.Y = 0f;
        var l = fwd.Length();
        if (!(l > 1e-5f) || !float.IsFinite(side) || MathF.Abs(side) < 1e-4f) return p;
        var right = Right(fwd / l);
        return FromTo(Vector3.UnitY, Vector3.Normalize(Vector3.UnitY - right * side)) * p;
    }

    /// <summary>水平朝向的右手方向（水平、单位长）。</summary>
    public static Vector3 Right(Vector3 fwdLevel) => Vector3.Normalize(Vector3.Cross(Vector3.UnitY, fwdLevel));

    /// <summary>地面沿 right 方向每米的抬升（由法线算；两者同一空间，right 水平）。</summary>
    public static float SideRise(Vector3 normal, Vector3 right)
    {
        if (!float.IsFinite(normal.X + normal.Y + normal.Z) || !(normal.Y > 0.5f)) return 0f;
        return -Vector3.Dot(normal, right) / normal.Y;
    }

    /// <summary>临界阻尼弹簧的一步（x、v；omega = 4.74 / 到达 5% 的时间）。</summary>
    public static void Spring(ref float x, ref float v, float target, float omega, float dt)
    {
        var y = x - target;
        var c = v + omega * y;
        var e = MathF.Exp(-omega * dt);
        x = (y + c * dt) * e + target;
        v = (v - omega * c * dt) * e;
        if (!float.IsFinite(x) || !float.IsFinite(v)) { x = target; v = 0f; }
    }

    public static float SmoothStep(float e0, float e1, float x)
    {
        var t = Math.Clamp((x - e0) / (e1 - e0), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    public static float Approach(float x, float target, float step) => x < target ? MathF.Min(x + step, target) : MathF.Max(x - step, target);
}
