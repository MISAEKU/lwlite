using System;
using System.Numerics;

namespace LightwardenLite.Game;

/// <summary>
/// 阴天与黄昏的"光方向抬升" —— 原版 Lightwarden 的 <c>Overcast</c>（plugin/Overcast.cs，AGPL v3）
/// 里**纯数学的那一小块**，按行移植。
///
/// 原版 Overcast 有 260 行，绝大部分是在算"云量"这件事本身：按区域 + 一天 96 个时段
/// 学习"晴天时太阳该多亮"，再拿当前太阳亮度反推被云遮了多少。那套东西是给它自己的
/// 体积云渲染器喂参数的，我们不画云，学它没意义（而且它每进一个新区域都要先"学"半小时）。
///
/// 于是这里只留下两件真正作用在**画面**上的事：
///
///   ① <see cref="SunLift"/> + <see cref="Lifted"/>：把光的入射方向按云量往天顶抬。
///      阴天时太阳不该还像聚光灯一样斜射进来 —— 抬起来之后地面照度更均匀、
///      影子变短变软，就是"阴天"该有的样子。
///
///   ② 云量不再靠学习，直接用原版那张「天气 → 云量」表（<see cref="TableCover"/>）。
///      代价是分不清"这个区域这个时段本来就该暗"，收益是**不需要热身**、
///      任何时候看一眼都是对的。
/// </summary>
internal static class OvercastLift
{
    /// <summary>云量随时间缓动的时间常数（秒）。原版 CloudEaseSeconds。</summary>
    public const float CloudEaseSeconds = 8f;

    /// <summary>抬升后光方向至少离天顶多少度（避免抬成垂直照射，那样完全没影子）。原版默认也是 8°。</summary>
    public const float DefaultLeastFromUp = 8f;

    /// <summary>
    /// 天气 → 云量（原版 Overcast.CoverByWeather，逐项照抄）。
    /// 1 晴朗 2 晴 3 多云 4 雾 5 风 6 强风 7 雨 8 阵雨 9 雷 10 雷暴
    /// 11 尘暴 12 沙暴 13 热浪 14 热波 15 雪 16 暴雪
    /// </summary>
    private static readonly float[] CoverByWeather =
    {
        //  index 0/1  2     3     4     5     6     7     8     9    10    11    12    13    14    15    16
        0f, 0f, 0f, 0.85f, 0.90f, 0.20f, 0.30f, 1.00f, 0.80f, 1.00f, 1.00f, 0.70f, 0.70f, 0f, 0f, 1.00f, 1.00f,
    };

    /// <summary>这个天气的云量（0~1）。超出 1~16 或未知 → 0（当作晴，不动）。</summary>
    public static float TableCover(int weather)
        => weather >= 1 && weather < CoverByWeather.Length ? CoverByWeather[weather] : 0f;

    private static float C(float v) => float.IsFinite(v) ? Math.Clamp(v, 0f, 1f) : 0f;
    private static float K(float k, float most) => float.IsFinite(k) ? Math.Clamp(k, 0f, most) : 0f;

    /// <summary>
    /// 抬升量 t（0~1）：按云量算，<paramref name="k"/> 是强度倍率（1 = 满抬）。
    /// <paramref name="cloud"/> / <paramref name="least"/> 是原版给"多云但天气表说晴"留的兜底，这里保留接口但不启用。
    /// </summary>
    public static float SunLift(float cover, float k, float cloud = 0f, float least = 0f)
        => Math.Clamp(K(k, 1f) * MathF.Max(C(cover), C(least) * C(cloud)), 0f, 1f);

    /// <summary>
    /// 把"指向某个光源"的方向抬起来：抬 <paramref name="t"/> 倍"它与天顶之间的夹角"，
    /// 罗盘方位（水平方向）保持不动。于是影子还是朝着原来那个方向，只是变短了。
    ///
    /// <paramref name="leastFromUp"/>：抬到位之后至少离天顶这么多度 —— 完全垂直的光没有影子，
    /// 那比不抬更假。
    /// </summary>
    public static Vector3 Lifted(Vector3 toward, float t, float leastFromUp = 0f)
    {
        if (!(t > 0f) || !float.IsFinite(t)) return toward;
        var c = Math.Clamp(toward.Y, -1f, 1f);
        var flat = new Vector3(toward.X, 0f, toward.Z);
        var fl = flat.Length();
        if (!(fl > 1e-6f)) return toward;
        flat /= fl;
        var was = MathF.Acos(c);                                    // 与天顶的夹角
        var floor = float.IsFinite(leastFromUp) ? MathF.Max(leastFromUp, 0f) * MathF.PI / 180f : 0f;
        var fromUp = MathF.Max(was * (1f - Math.Min(t, 1f)), MathF.Min(floor, was));
        return new Vector3(flat.X * MathF.Sin(fromUp), MathF.Cos(fromUp), flat.Z * MathF.Sin(fromUp));
    }

    /// <summary>
    /// 黄昏补偿：太阳越低，越把光往上收一点。
    ///
    /// 为什么需要：光方向接近水平时，阴影贴图的斜投影会把一个纹素拉成几十厘米，
    /// 影子边缘会碎成锯齿、还会出现"影子浮在空中"。原版没做这一项（它靠更大的阴影图硬扛），
    /// 这里给个可选项，默认**关**——因为抬起来就等于放弃长影子，那是这个插件最初的目的。
    /// </summary>
    public static float DuskLift(float elevationDegrees, float bandDegrees, float strength)
    {
        if (!(strength > 0f) || !(bandDegrees > 0f) || !float.IsFinite(elevationDegrees)) return 0f;
        var t = 1f - Math.Clamp(elevationDegrees / bandDegrees, 0f, 1f);
        return t * t * (3f - 2f * t) * Math.Clamp(strength, 0f, 1f);
    }
}
