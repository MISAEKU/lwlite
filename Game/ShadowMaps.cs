using System;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;

namespace LightwardenLite.Game;

/// <summary>
/// 太阳阴影图尺寸。
///
/// 原版（plugin/ShadowMapSizes.cs，443 行）是**自己 CreateTexture2D 造四张图再把 RTM 的槽位热换掉**，
/// 还要管引用计数、视频内存预算、级联距离重算。那套能跑，但只要一个偏移或格式不对就是崩游戏。
///
/// 这一版先走一条风险低得多的路：<c>shadowmap.init</c> 的第二个参数是 <c>int* size</c>，
/// **在 Original 之前把它改大**，让游戏自己按新尺寸建图。这样尺寸字段、
/// 级联偏移、着色器 UV 全由游戏自己保持一致，我们完全不用碰纹理对象。
///
/// 唯一的未知：游戏到底读不读这个 size（还是只把它当输出写回来）。
/// 所以 Original 跑完立刻回读 <c>rtm+0x430</c> 的实际尺寸 —— HUD 上直接显示
/// 「请求 3072×15360 / 实际 3072×15360 或 2048×10240」。
/// 认了就是零成本拿到 2.25 倍阴影精度；不认我们就知道该走原版那条路，而不是又猜一轮。
///
/// 注意：关掉之后已经建好的大图不会自动缩回去 —— 要等游戏自己重建
/// （切一次画质、重进区域、或重启）。这是这条路唯一的代价。
/// </summary>
internal sealed unsafe class ShadowMaps : IDisposable
{
    /// <summary>shadowmap.init 的完整特征码（原版 GameProbeTable id=shadowmap.init）。</summary>
    private const string InitSig =
        "48 89 5C 24 10 48 89 6C 24 18 48 89 74 24 20 57 41 54 41 55 41 56 41 57 48 81 EC B0 00 00 00 " +
        "48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 A0 00 00 00 48 8B 02";

    /// <summary>函数头 15 字节（逐字节比对用，不含通配）。</summary>
    private const string InitPrologue =
        "48 89 5C 24 10 48 89 6C 24 18 48 89 74 24 20 57 41 54 41 55 41 56 41 57 48 81 EC B0 00 00 00";

    /// <summary>
    /// 函数**中段**锚点（0.8.6 加固）。两条都不含 rip 相对位移，全 .text 唯一。
    /// 函数在 RVA 0x2D9A40，长 0x41C；锚点分别在 +0x26 与 +0xC0。
    /// 为什么不再只看函数头：运行时会把某些函数/基本块的开头整段换成间接跳转（HANDOFF §3.2f），
    /// 那之后"函数头逐字节相符"这种校验必然失败，而中段这两句不会被碰。
    /// </summary>
    private static readonly string[] Anchors =
    {
        "48 33 C4 48 89 84 24 A0 00 00 00 48 8B 02 BD 03",
        "4C 8B E8 89 6C 24 28 48 89 44 24 60 C7 44 24 20",
    };

    /// <summary>认身份：函数体里含任一锚点，或函数头与原版逐字节一致。</summary>
    private static bool Accept(nint start, int size)
    {
        if (size < 0x100 || size > 0x800) return false;
        if (SigScan.Contains(start, size, Anchors[0])) return true;
        if (SigScan.Contains(start, size, Anchors[1])) return true;
        return SigScan.StartsWith(start, InitPrologue);
    }

    /// <summary>定位诊断（<c>/lwlite sig</c>）。</summary>
    public static string SigReport()
        => SigScan.Describe(Anchors, 0x2D9A40);

    /// <summary>RenderTargetManager 里的尺寸字段（x, y 各 int）。</summary>
    private const int GlobalSize = 0x430;
    /// <summary>纹理边长上限（D3D11 feature level 11_1）。</summary>
    private const int MaxDim = 16384;

    private delegate byte InitDelegate(nint rtm, int* size);

    private Hook<InitDelegate>? hook;
    private bool tried;
    private volatile bool active;
    private int wantWidth = 3072;

    public string Status { get; private set; } = "未启动";
    public string HookStatus { get; private set; } = "未建立";
    public bool Failed { get; private set; }

    public long Remakes { get; private set; }
    public long Requested { get; private set; }
    public long Honoured { get; private set; }
    public int RequestW, RequestH;
    public int ActualW, ActualH;
    public int GameW, GameH;
    public int Strips = 5;

    /// <summary>游戏是否真的采纳了我们请求的尺寸。没请求过时为 null。</summary>
    public bool? HonouredNow => Requested == 0 ? null : ActualW == RequestW && ActualH == RequestH;

    public void Set(bool on, int width)
    {
        active = on && !Failed;
        wantWidth = Math.Clamp(width, 256, MaxDim);
    }

    public void Tick(IGameInteropProvider interop, ISigScanner scanner, bool on, int width)
    {
        Set(on, width);
        if (!active) { Status = Failed ? "出错后已关闭" : "关"; return; }
        if (!EnsureHook(interop, scanner)) { Status = HookStatus; return; }
        if (Remakes == 0) { Status = "等待游戏重建阴影图（切一次画质或重进区域即可触发）"; return; }
        if (Requested == 0)
        {
            Status = $"游戏当前 {GameW}×{GameH}（{Strips} 级模块），没有改动";
            return;
        }
        Status = HonouredNow == true
            ? $"已生效：{GameW}×{GameH} → {RequestW}×{RequestH}（{Strips} 级模块）"
            : $"游戏忽略了尺寸参数：请求 {RequestW}×{RequestH}，实际仍是 {ActualW}×{ActualH}";
    }

    private bool EnsureHook(IGameInteropProvider interop, ISigScanner scanner)
    {
        if (hook != null) return true;
        if (tried) return false;
        tried = true;
        try
        {
            if (!SigScan.Resolve(Anchors, Accept, new[] { InitSig }, scanner, out var at, out var how) || at == 0)
            {
                HookStatus = "找不到游戏的阴影图初始化函数（中段锚点与特征码都没命中）：已关闭。\n" + how;
                Plugin.Log.Warning("[LWLite] 阴影图: " + HookStatus);
                return false;
            }
            hook = interop.HookFromAddress<InitDelegate>(at, Detour);
            hook.Enable();
            HookStatus = $"已建立 @ 0x{at:X}（{how}）";
            Plugin.Log.Information($"[LWLite] 阴影图: 已钩住初始化 @ 0x{at:X}（{how}）");
            return true;
        }
        catch (Exception ex)
        {
            try { hook?.Dispose(); } catch { }
            hook = null;
            HookStatus = "建立失败：" + ex.Message;
            Plugin.Log.Error(ex, "[LWLite] 阴影图: 钩子建立失败");
            return false;
        }
    }

    private byte Detour(nint rtm, int* size)
    {
        var h = hook;
        if (h == null) return 0;

        var askW = 0;
        var askH = 0;
        try
        {
            if (active && rtm != 0 && size != null && size[0] > 0 && size[1] > 0)
            {
                GameW = size[0];
                GameH = size[1];
                Strips = Math.Clamp(size[1] / size[0], 1, 8);

                var maxW = Math.Max(256, MaxDim / Strips);
                var w = Math.Clamp(wantWidth, 256, maxW);
                if (w > size[0])
                {
                    askW = w;
                    askH = Math.Min(MaxDim, w * Strips);
                    // 在 Original 之前改：让游戏自己按这个尺寸建图，尺寸字段/级联偏移由它保持一致
                    size[0] = askW;
                    size[1] = askH;
                    RequestW = askW;
                    RequestH = askH;
                    Requested++;
                }
            }
        }
        catch (Exception ex)
        {
            Failed = true;
            Status = "改写尺寸时出错，已关闭：" + ex.Message;
            Plugin.Log.Error(ex, "[LWLite] 阴影图: 改写尺寸失败");
        }

        var ok = h.Original(rtm, size);
        Remakes++;

        try
        {
            if (rtm != 0)
            {
                ActualW = *(int*)(rtm + GlobalSize);
                ActualH = *(int*)(rtm + GlobalSize + 4);
                if (askW != 0 && ActualW == askW && ActualH == askH) Honoured++;
            }
        }
        catch (Exception ex)
        {
            Failed = true;
            Status = "回读实际尺寸时出错，已关闭：" + ex.Message;
            Plugin.Log.Error(ex, "[LWLite] 阴影图: 回读尺寸失败");
        }
        return ok;
    }

    public void Dispose()
    {
        active = false;
        try { hook?.Disable(); } catch (Exception ex) { Plugin.Log.Error(ex, "[LWLite] 阴影图: 关闭钩子失败"); }
        try { hook?.Dispose(); } catch { }
        hook = null;
    }
}
