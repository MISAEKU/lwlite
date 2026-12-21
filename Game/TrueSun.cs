using System;
using System.Numerics;
using System.Threading;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Environment;

namespace LightwardenLite.Game;

/// <summary>
/// 真实太阳方向 —— 原版 Lightwarden 的 <c>SunAngle</c>（plugin/SunAngle.cs，AGPL v3）精简移植。
///
/// 这一版只做它最核心的一件事，也是"影子对不上太阳"的正解：
///
///   游戏把**太阳可见的位置**（<c>EnvManager+0x690</c>）和**打光的方向**（<c>+0x4F0</c>）
///   当成两个独立的值，而后者被固定在一个很陡的角度上（所以你在 FF14 里几乎见不到长影子）。
///   Lightwarden 的做法是在游戏的"环境交接给渲染器"函数里，把 <c>+0x4F0</c>
///   改写成指向那颗**看得见的太阳**的方向 —— 于是阴影自然就跟着太阳走了。
///
/// 上一版我干的是"每帧把方向乘个偏移、把强度乘 1.35"，那是拿外部值硬顶，
/// 既会和游戏打架（越乘越亮，1.35^n 能把屏幕烧了），也根本动不了阴影角度。
///
/// 相对原版删掉的：太阳滑行（SunGlide，避免游戏按秒跳太阳时的顿感）、
/// 阴天抬升（Overcast.Lifted）、黎明黄昏过渡淡入。核心的"改写方向"一行没动。
/// </summary>
internal sealed unsafe class TrueSun : IDisposable
{
    private const int LightOffset = 0x4F0;    // float3：光的行进方向（从太阳射向地面）
    private const int SkySunOffset = 0x690;   // float3：看得见的太阳方向（单位向量，指向上方）

    /// <summary>env.handover_fn 的函数头（原版 GameProbeTable 里 id=env.handover_fn）。</summary>
    private const string HandOverSig =
        "48 8B C4 48 89 58 10 48 89 70 18 48 89 78 20 55 41 54 41 55 41 56 41 57 48 8D A8 F8 FE FF FF 48 81 EC E0 01 00 00 0F 29 70 C8 0F 29 78 B8";

    /// <summary>
    /// 函数**中段**锚点（0.8.6 加固）。两条都不含 rip 相对位移，所以既不受重定位影响，
    /// 也不受"运行时把基本块开头换成间接跳转"的影响（HANDOFF §3.2f）。
    ///
    /// 这个函数在 RVA 0x752D0，长 0x2837；两条锚点分别在 +0x400 与 +0x800，
    /// 都在函数体深处，跟入口那 40 个字节没有任何关系。各自全 .text 唯一（已用静态扫描核对）。
    /// </summary>
    private static readonly string[] Anchors =
    {
        "C3 0F 54 C1 41 0F 2F C6 76 2B 45 0F 2F FB 76 06",
        "F3 0F 5E 00 48 8D 44 24 30 44 0F 2F F0 F3 0F 11",
    };

    /// <summary>认身份：函数体里含任一锚点，或函数头与原版逐字节一致。</summary>
    private static bool Accept(nint start, int size)
    {
        if (size < 0x100 || size > 0x8000) return false;
        if (SigScan.Contains(start, size, Anchors[0])) return true;
        if (SigScan.Contains(start, size, Anchors[1])) return true;
        return SigScan.StartsWith(start, HandOverSig);
    }

    /// <summary>定位诊断（<c>/lwlite sig</c>）。</summary>
    public static string SigReport()
        => SigScan.Describe(Anchors, 0x752D0);

    private delegate void HandOverDelegate(nint env, float dayTime, float timeScale);

    private Hook<HandOverDelegate>? hook;
    private bool tried;
    private volatile bool enabled;

    public string Status { get; private set; } = "未启动";
    public string HookStatus { get; private set; } = "未建立";
    public bool Failed { get; private set; }

    /// <summary>游戏自己的光仰角（度）。</summary>
    public float GameElevation { get; private set; }
    /// <summary>改写之后用的光仰角（度）。</summary>
    public float UsedElevation { get; private set; }
    /// <summary>天空中那颗太阳的仰角（度）。</summary>
    public float SkyElevation { get; private set; } = float.NaN;
    public bool IsDay { get; private set; }

    // 配置
    public float MinElevationDegrees = 15f;
    public float Amount = 1f;

    /// <summary>太阳滑行的时间常数（秒）。0 = 直接贴到目标（游戏按秒跳太阳时影子会一顿一顿）。</summary>
    public float SmoothSeconds = 0.35f;

    // ── 阴天与黄昏的光方向抬升（原版 Overcast.SunLift / Lifted） ──────────────
    /// <summary>阴天抬升强度（0 = 关，1 = 满抬）。云量来自天气表。</summary>
    public float LiftAmount = 0.6f;
    /// <summary>抬到位之后光方向至少离天顶多少度。完全垂直的光没有影子。</summary>
    public float LeastFromUp = OvercastLift.DefaultLeastFromUp;
    /// <summary>黄昏额外抬升强度（0 = 关）。开大了落日影子就不再长 —— 默认关。</summary>
    public float DuskStrength;
    /// <summary>太阳低于这个仰角开始算"黄昏"。</summary>
    public float DuskBand = 20f;

    /// <summary>当前天气 id（1~16）。</summary>
    public int Weather { get; private set; } = -1;
    /// <summary>当前天气的云量（已缓动）。</summary>
    public float Cover { get; private set; }
    /// <summary>这一帧因为抬升而多抬了几度（正数）。</summary>
    public float LiftDegrees { get; private set; }

    private float coverEased;
    private bool hasCover;
    private double lastLiftTime;

    /// <summary>角度差超过这个值就直接贴过去（换区域 / 天气突变 / GPose），不做滑行。开发版可调，默认 8。</summary>
    public float SnapDegrees = 8f;
    /// <summary>天气云量缓动时间常数（秒）。开发版可调，默认 8。</summary>
    public float CloudEaseSeconds = 8f;

    // 滑行状态
    private Vector3 smoothToward;
    private bool hasSmooth;
    private double lastHandOver;
    private static readonly double TickSeconds = 1.0 / System.Diagnostics.Stopwatch.Frequency;

    /// <summary>上一次改写时，滑行是否真的在中途（= 游戏刚跳过一格）。</summary>
    public bool Gliding { get; private set; }

    public void SetEnabled(bool on) => enabled = on;

    private bool EnsureHook(IGameInteropProvider interop, ISigScanner scanner)
    {
        if (hook != null) return true;
        if (tried) return false;
        tried = true;
        try
        {
            if (!SigScan.Resolve(Anchors, Accept, new[] { HandOverSig }, scanner, out var at, out var how) || at == 0)
            {
                HookStatus = "找不到游戏的环境交接函数（中段锚点与特征码都没命中）：已关闭。\n" + how;
                Plugin.Log.Warning("[LWLite] 太阳: " + HookStatus);
                return false;
            }
            hook = interop.HookFromAddress<HandOverDelegate>(at, Detour);
            hook.Enable();
            HookStatus = $"已建立 @ 0x{at:X}（{how}，RVA 0x{SigScan.Rva(at):X}）";
            Plugin.Log.Information($"[LWLite] 太阳: 已钩住环境交接 @ 0x{at:X}");
            return true;
        }
        catch (Exception ex)
        {
            try { hook?.Dispose(); } catch { }
            hook = null;
            HookStatus = "建立失败：" + ex.Message;
            Plugin.Log.Error(ex, "[LWLite] 太阳: 钩子建立失败");
            return false;
        }
    }

    /// <summary>每帧开头调用一次：更新状态、按需建立钩子。</summary>
    public void Tick(IGameInteropProvider interop, ISigScanner scanner, bool wantOn)
    {
        enabled = wantOn && !Failed;
        if (!enabled)
        {
            Status = Failed ? "出错后已关闭" : "关";
            return;
        }
        if (!EnsureHook(interop, scanner)) { Status = HookStatus; return; }
        if (GetHookCalls() == 0) { Status = "等待游戏交接光照…"; return; }
        if (GetMatched() == 0)
        {
            Status = $"钩子被调用了 {GetHookCalls()} 次，但拿到的指针不是 EnvManager —— 一个字节都没改。";
            return;
        }
        var lift = LiftDegrees > 0.05f ? $"｜抬升 +{LiftDegrees:0.#}°（天气 {Weather}，云量 {Cover:0.00}）" : "";
        Status = IsDay
            ? $"生效：光仰角 {GameElevation:0.#}° → {UsedElevation:0.#}°（天上太阳 {SkyElevation:0.#}°），已改写 {GetWrites()} 次{lift}"
            : $"夜间：保持游戏自己的月光（天上太阳 {SkyElevation:0.#}°）";
    }

    private void Detour(nint env, float dayTime, float timeScale)
    {
        var h = hook;
        if (h == null) return;
        // 必须在 Original 之前改：交接函数会把 +0x4F0 拷给渲染器，拷完再改就没用了
        if (enabled && !Failed)
        {
            try { BeforeHandOver(env); }
            catch (Exception ex)
            {
                Failed = true;
                Status = "出错后已关闭（见 dalamud.log）";
                Plugin.Log.Error(ex, "[LWLite] 太阳: 改写光照方向失败，本会话关闭");
            }
        }
        h.Original(env, dayTime, timeScale);
    }

    private void BeforeHandOver(nint env)
    {
        Interlocked.Increment(ref hookCallsField);
        var mgr = EnvManager.Instance();
        if (mgr == null || env == 0 || (nint)env != (nint)mgr) return;
        Interlocked.Increment(ref matchedField);

        var b = (byte*)env;
        var light = (Vector3*)(b + LightOffset);
        var game = *light;
        if (!IsUnit(game)) return;

        var toward = Vector3.Normalize(-game);   // 光行进方向取反 = 指向太阳
        GameElevation = Elevation(toward);

        var hours = mgr->DayTimeSeconds / 3600f;
        IsDay = hours >= 6f && hours < 18f;

        // 天气只在白天用来决定"要不要把光抬起来"，所以夜间读到什么都无所谓
        Weather = mgr->ActiveWeather;

        var sky = *(Vector3*)(b + SkySunOffset);
        SkyElevation = IsUnit(sky) ? Elevation(sky) : float.NaN;

        // 只在白天改：夜里那颗是月亮，游戏自己的月光方向没有问题
        if (!IsDay || !float.IsFinite(SkyElevation)) { UsedElevation = GameElevation; hasSmooth = false; return; }

        var target = TowardSun(toward, sky, MinElevationDegrees, Amount);
        if (!IsUnit(target)) { UsedElevation = GameElevation; return; }

        target = Smooth(target);

        // 抬升放在滑行**之后**：滑行负责"别一顿一顿"，抬升负责"别斜射"。
        // 反过来的话滑行会把抬升的差值也一起抹平，天气一变要等它慢慢爬。
        target = Lift(target);

        UsedElevation = Elevation(target);
        *light = -target;
        Interlocked.Increment(ref writesField);
    }

    /// <summary>
    /// 按云量与太阳仰角把光方向往天顶抬。
    ///
    /// 阴天：云量直接查天气表（不学习），缓动 8 秒，抬升量 = 云量 × 强度。
    /// 黄昏：太阳低于 DuskBand 度时按平滑曲线额外抬，强度默认 0。
    /// 两者取较大的那个 —— 阴天的黄昏不该抬两遍。
    /// </summary>
    private Vector3 Lift(Vector3 toward)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp() * TickSeconds;
        var dt = lastLiftTime > 0 ? now - lastLiftTime : 0;
        lastLiftTime = now;

        var raw = OvercastLift.TableCover(Weather);
        if (!hasCover || !(dt > 0) || dt > 5)
        {
            coverEased = raw;
            hasCover = true;
        }
        else
        {
            coverEased += (raw - coverEased) * (1f - MathF.Exp(-(float)dt / MathF.Max(CloudEaseSeconds, 0.05f)));
        }
        if (!float.IsFinite(coverEased)) coverEased = 0f;
        Cover = coverEased;

        var lf = OvercastLift.SunLift(coverEased, LiftAmount);
        var dusk = OvercastLift.DuskLift(Elevation(toward), DuskBand, DuskStrength);
        if (dusk > lf) lf = dusk;
        if (!(lf > 0f)) { LiftDegrees = 0f; return toward; }

        var raised = OvercastLift.Lifted(toward, lf, LeastFromUp);
        if (!IsUnit(raised)) { LiftDegrees = 0f; return toward; }
        LiftDegrees = Elevation(raised) - Elevation(toward);
        return raised;
    }

    private long hookCallsField, writesField, matchedField;

    /// <summary>
    /// 太阳滑行。
    ///
    /// 游戏不是连续移动太阳的：它按秒（有时更久）跳一格。我们照抄了真实方向之后，
    /// 这一跳就变成阴影方向的一顿 —— 原版为此写了 200 行的 SunGlide 去测步长再补间。
    /// 这里用一个更短的等价物：指数滑行 + 大跳直接贴。
    ///
    /// tau = <see cref="SmoothSeconds"/>（默认 0.35 s）：一秒一跳的情况下，
    /// 0.35 s 内走到 63%、1 s 内到 94% —— 视觉上就是"影子在缓慢挪"，而不会真的落后一格。
    /// 角度差超过 <see cref="SnapDegrees"/> 说明不是时间流逝，是换区域/天气突变/GPose 出来，
    /// 直接贴过去，避免影子横跨半个屏幕飘过去。
    /// </summary>
    private Vector3 Smooth(Vector3 target)
    {
        var now = System.Diagnostics.Stopwatch.GetTimestamp() * TickSeconds;
        var dt = lastHandOver > 0 ? now - lastHandOver : 0;
        lastHandOver = now;

        if (!hasSmooth || !(SmoothSeconds > 0f) || !(dt > 0) || dt > 0.5)
        {
            hasSmooth = true;
            smoothToward = target;
            Gliding = false;
            return target;
        }

        var angle = AngleDegrees(smoothToward, target);
        if (angle > SnapDegrees)
        {
            smoothToward = target;
            Gliding = false;
            return target;
        }

        var k = 1f - MathF.Exp(-(float)dt / SmoothSeconds);
        var mixed = smoothToward + (target - smoothToward) * k;
        var len = mixed.Length();
        if (!(len > 1e-4f) || !float.IsFinite(len)) { smoothToward = target; Gliding = false; return target; }
        smoothToward = mixed / len;
        Gliding = angle > 0.01f;
        return smoothToward;
    }

    /// <summary>两个单位向量之间的夹角（度）。</summary>
    public static float AngleDegrees(Vector3 a, Vector3 b)
    {
        var d = Vector3.Dot(Vector3.Normalize(a), Vector3.Normalize(b));
        return MathF.Acos(Math.Clamp(d, -1f, 1f)) * 180f / MathF.PI;
    }

    /// <summary>指向看得见的那颗太阳的方向；仰角不低于 minElevation（游戏会压得很高，压回去了就没长影子）。</summary>
    public static Vector3 TowardSun(Vector3 gameToward, Vector3 sky, float minElevationDegrees, float amount)
    {
        var horizontal = new Vector3(sky.X, 0, sky.Z);
        horizontal = horizontal.LengthSquared() > 1e-8f ? Vector3.Normalize(horizontal) : new Vector3(0, 0, 1);
        var elevation = MathF.Max(Elevation(Vector3.Normalize(sky)), Math.Clamp(minElevationDegrees, 1f, 89f)) * MathF.PI / 180f;
        var sunToward = horizontal * MathF.Cos(elevation) + new Vector3(0, MathF.Sin(elevation), 0);
        var toward = Vector3.Normalize(Vector3.Lerp(gameToward, sunToward, Math.Clamp(amount, 0f, 1f)));
        return IsUnit(toward) ? toward : sunToward;
    }

    private static bool IsUnit(Vector3 v)
        => float.IsFinite(v.X + v.Y + v.Z) && MathF.Abs(v.Length() - 1f) < 0.05f;

    public static float Elevation(Vector3 v) => MathF.Asin(Math.Clamp(v.Y, -1f, 1f)) * 180f / MathF.PI;

    public long GetHookCalls() => Interlocked.Read(ref hookCallsField);    public long GetMatched() => Interlocked.Read(ref matchedField);
    public long GetWrites() => Interlocked.Read(ref writesField);

    /// <summary>
    /// 只读探针：把游戏自己的「光照块」（EnvState +0x20 起 16 个 float）打出来。
    ///
    /// 存在的理由：原版 Lightwarden 的 <c>LightingControls</c> 就是按这 16 个数的结构
    /// 调「环境光强度 / 阴影冷暖 / 月光强度 / 日光强度」的 —— 那是"金属反光更立起来"的
    /// 唯一不需要 ReShade 的做法（少一点平摊的环境光，多一点方向性日光，高光自然就跳出来）。
    /// 但在没看清这 16 个数各自是什么之前就往里写，就是 0.5 版那个 1.35^n 烧屏的老路。
    /// 所以先只读。
    /// </summary>
    public static string DumpLightBlock()
    {
        var mgr = EnvManager.Instance();
        if (mgr == null) return "没有 EnvManager（先进游戏）";
        var b = (byte*)mgr;
        var sb = new System.Text.StringBuilder();
        sb.Append("EnvManager+0x20 起的 16 个 float（游戏自己的光照块）：\n");
        for (var i = 0; i < 16; i++)
        {
            var v = *(float*)(b + 0x20 + i * 4);
            sb.Append($"[{i:00}] 0x{0x20 + i * 4:X2} = {v,10:0.####}");
            if (i % 2 == 1) sb.Append('\n');
        }
        sb.Append($"方向 +0x4F0 = {*(Vector3*)(b + LightOffset)}\n");
        sb.Append($"太阳 +0x690 = {*(Vector3*)(b + SkySunOffset)}\n");
        return sb.ToString();
    }

    public void Dispose()
    {
        enabled = false;
        try { hook?.Disable(); } catch (Exception ex) { Plugin.Log.Error(ex, "[LWLite] 太阳: 关闭钩子失败"); }
        try { hook?.Dispose(); } catch { }
        hook = null;
    }
}
