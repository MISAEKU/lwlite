using System;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace LightwardenLite.Game;

/// <summary>
/// 体积云 —— 往 Lightwarden add-on 的共享内存里写云参数。
///
/// ## 为什么这条路是对的
///
/// 原版 Lightwarden 是三块拼起来的：**ReShade add-on（C++，闭源）+ ReShade 效果 + 这个 Dalamud 插件**。
/// 体积云、环境光遮蔽、盔甲反射**全在 add-on 里**，插件只负责把参数喂过去 —— 走的是命名共享内存
/// <c>Local\Lightwarden.Atmos.v1</c>（4096 字节定长布局）。
///
/// 这台机器上 add-on 是**真的在跑的**（<c>D:\FF14\…\game\Lightwarden.addon64</c>，ReShade.log 里
/// <c>Lightwarden add-on 1.207.3: loaded</c>）。所以"自己写 ReShade 钩子"是伪需求 ——
/// 钩子早就在 add-on 里了，缺的只是**没人喂参数**（原版插件没启用）。
///
/// ## 布局来源
///
/// 全部偏移照抄原版 <c>plugin/SharedLayout.g.cs</c>（AGPL v3），写入顺序照抄
/// <c>AtmosBridge.PublishClouds</c>。不做任何"我觉得应该这样"的改动 —— 这个布局是 add-on 的二进制契约，
/// 差一个字段就是对不上。
///
/// ## 参数来源（0.8.9 起）
///
/// 0.8.7 / 0.8.8 我写的是**预设里那几个"形状表关掉时才用"的兜底值**（云底 986 / 厚 1701 / 速度 20），
/// 拿它们当"云的样子"，出来当然丑 —— 那是扁的一层板，不是云。
///
/// 原版真正喂给 add-on 的是 <c>Clouds.ProfileOfWeather</c> **逐天气七项形状表**
/// （云底 / 厚度 / 云型 / 破碎度 / 风速 / 卷云 / 塔状），再经 <c>Trimmed()</c> 用配置微调。
/// 这一版把那张表原样搬过来了：晴天的薄高云、雨天的低厚层云、雷雨的塔状云，各自都不一样。
///
/// ## 安全边界
///
/// **只写云的那几个字段**，别的一律不碰：文件里同时住着雾、灯、水、天气层等一堆区域，
/// 而且那些区域里有 add-on 自己写的回执（比如 <c>+128</c> 的 add-on 版本号）。乱写会把雾搞坏。
/// 唯一的例外是开头的 Magic / Version 两个 uint —— 原版也是在这里认领这块内存的。
///
/// 写入用"seq 奇偶"协议：先把 seq 写成奇数（读方看到奇数就重试），写完字段再写回偶数。
/// </summary>
internal sealed unsafe class AtmosClouds : IDisposable
{
    private const string MappingName = @"Local\Lightwarden.Atmos.v1";
    private const uint Magic = 0x5441574C;   // 'LWAT'
    private const uint LayoutVersion = 1;
    private const int Bytes = 4096;

    // ── Fog 头：认领这块内存（原版 Ensure() 干的就是这两行） ────────────────
    private const int FogMagic = 0;
    private const int FogVersion = 4;
    /// <summary>add-on 自己写进来的版本号（minor，30703 = 1.207.3）。0 = 没有 add-on 在跑。</summary>
    private const int FogAddonMinor = 128;

    // ── Clouds 区（SharedLayout.g.cs: RegionBase 3760, RegionSize 192） ─────
    private const int CSeq = 3760;
    private const int CVersion = 3764;
    private const int CTick = 3768;
    private const int CFlags = 3776;
    private const int CCover = 3780;
    private const int CBase = 3784;
    private const int CThickness = 3788;
    private const int CSpeed = 3792;
    private const int CWindDeg = 3796;
    private const int CDensity = 3800;
    private const int CSun = 3804;
    private const int CSky = 3808;
    private const int CReach = 3812;
    private const int CFade = 3816;
    private const int CSize = 3820;
    private const int CGlow = 3824;
    private const int CSteps = 3828;
    private const int CKType = 3832;
    private const int CKRagged = 3836;
    private const int CKCirrus = 3840;
    private const int CKCirrusH = 3844;
    private const int CKBanks = 3848;
    private const int CKTowers = 3852;
    private const int CASeq = 3856;
    private const int CStatus = 3860;

    // ── CloudsS（RegionBase 2688） ─────────────────────────────────────────
    private const int SMoon = 2688;
    private const int SNight = 2692;
    private const int SMoonLight = 2696;
    private const int SMoonFloor = 2700;
    private const int SShadow = 2704;
    private const int SShadowSteps = 2708;
    private const int SShadowReach = 2712;
    private const int SRays = 2748;

    /// <summary>WeatherLayers.CloudsMid：Ac | As&lt;&lt;8 | Cc&lt;&lt;16 | (Height/50)&lt;&lt;24</summary>
    private const int MidPacked = 4028;

    // ── 缓动常数（原版 Clouds.EaseSeconds / ShapeEaseSeconds） ──────────────
    /// <summary>云量/密度的缓动时间尺度（秒）。原版 <c>k = 1 - exp(-dt * 3 / 20)</c>，即时间常数 ≈ 6.7 s。</summary>
    public const float CoverEaseSeconds = 20f;
    /// <summary>形状表的缓动时间尺度（秒）。原版 40 s，smoothstep 插值。</summary>
    public const float ShapeEaseSeconds = 40f;
    /// <summary>云堤（banks）在"全晴/全阴"附近收起来的宽度（原版 CloudsBanksEaseReach）。</summary>
    public const float BanksEaseReach = 0.25f;

    private MemoryMappedFile? file;
    private MemoryMappedViewAccessor? view;
    private byte* ptr;
    private bool failed;
    private long lastWriteTick = -1000;
    private bool lastOn;
    private uint lastFlags;

    public string Status { get; private set; } = "未启动";
    public bool Attached => ptr != null;
    public bool Failed => failed;
    public long Publishes { get; private set; }

    /// <summary>add-on 回执的云状态字（<c>+3860</c>）。bit0 = 它这一帧真的在画体积云。</summary>
    public uint AddonStatus { get; private set; }
    /// <summary>add-on 是否在出图。</summary>
    public bool Rendering => (AddonStatus & 1u) != 0;
    /// <summary>add-on 回执序号（<c>+3856</c>）：在动说明它每帧都读了。</summary>
    public uint AddonSeq { get; private set; }
    /// <summary>add-on 回报的版本号（0 = 没在跑）。</summary>
    public uint AddonMinor { get; private set; }

    /// <summary>
    /// 只写 Clouds 自己那一段（3760..3862）。默认开。
    ///
    /// 为什么要有这个开关：布局是从**新版**源码（1.208.1）抄的，而这台机器上的 add-on 是 **1.207.3**。
    /// Clouds 段自己有 seq 协议、自成一块，写错了 add-on 会整段丢弃；但云影（2688）和中层云（4028）
    /// 属于另外的区，版本要是挪过位置，写进去就会碰到别人的字段。所以默认先只动 Clouds，
    /// 等确认云真的出来了，再单独开那两块。
    /// </summary>
    public bool SafeMode = true;

    // ── 参数（由 Plugin 从配置灌进来） ─────────────────────────────────────
    public bool On = true;
    public bool HideGame = true;
    public float DensityMul = 1.7f;      // 倍率，乘在逐天气密度上（原版 config.CloudsDensity）
    public float Sun = 1.39f;
    public float Sky = 1.22f;
    public float FadeM = 59000f;
    public float CoverOffset;
    public int Steps = 63;
    public bool Shadows = true;
    /// <summary>当前天气 id（1~16），由 TrueSun 读出来给云量查表用。</summary>
    public int Weather = -1;
    /// <summary>当前区域 id（TerritoryType），用于"天区塔状云"（只有云海/翻云雾海/厄尔庇斯有）。</summary>
    public int Zone;
    /// <summary>天上那颗太阳的方向 Y（= sin 仰角）。月光权重用它。</summary>
    public float SkySunY = float.NaN;

    /// <summary>
    /// 云型表开关（原版 <c>config.CloudsTypes</c>）。开了才用逐天气形状表；
    /// 关了就是 986 m 云底 / 1701 m 厚 / 20 m/s 的一层板 —— 只剩排障价值。
    /// </summary>
    public bool Types = true;

    // 形状表的三项微调（原版 CloudsRaggedness / CloudsCirrusAmount / CloudsTowersHeight / CloudsTowersFar）
    public float Ragged = 0.59f;
    public float CirrusAmount = 0.38f;
    public float TowersHeight = 1f;
    public float TowersFar = 0.24f;

    // 云型附加层
    public bool Cirrus = true;
    public float CirrusHeight = 15000f;
    public bool Banks = true;
    public float BanksAmount = 0.6f;

    // 中层云（SafeMode 关掉才写）
    public bool Mid = true;
    public float MidAmount = 0.1f;
    public float MidHeight = 8000f;

    public bool Moon = true;
    public float ShadowStrength = 0.8f;

    /// <summary>"每帧全分辨率"（Flags bit4）。关着时 add-on 可能按帧轮换更新一部分像素，
    /// 快镜头下容易看见爬行/闪烁。默认开 —— 代价是更吃显卡。</summary>
    public bool Every = true;

    // ── 缓动状态 ───────────────────────────────────────────────────────────
    /// <summary>当前真正发出去的云量（缓动后）。</summary>
    public float CoverNow { get; private set; } = float.NaN;
    /// <summary>最近一次真正写进共享内存的云量。</summary>
    public float CoverSent { get; private set; }
    /// <summary>最近一次真正写进去的密度（逐天气密度 × 倍率）。</summary>
    public float DensitySent { get; private set; }
    /// <summary>最近一次真正写进去的形状（已按配置 Trim 过）。</summary>
    public Profile ShapeSent { get; private set; }

    /// <summary>当前形状（按 40 s smoothstep 缓动后，还没 Trim）。</summary>
    public Profile Shape { get; private set; } = TableProfile(2);
    private Profile shapeFrom;
    private Profile shapeTo = TableProfile(2);
    private float shapeProgress = 1f;
    private bool shapeStarted;
    private int shapeWeather = int.MinValue;

    private float densityNow = 1f;
    private bool started;
    private int lastZone = int.MinValue;
    private int lastWeather = int.MinValue;

    /// <summary>"Middle clouds" 当前值（缓动后）。</summary>
    public (float Ac, float As, float Cc) MidNow { get; private set; }
    private bool midStarted;

    // ── 表 ────────────────────────────────────────────────────────────────

    /// <summary>
    /// 逐天气形状。七项依次是：云底(m)、厚度(m)、云型(0 层云 ~ 1 塔状)、破碎度、
    /// 风速(m/s)、卷云量、远处塔状量。逐字照抄原版 <c>Clouds.ProfileOfWeather</c>。
    /// </summary>
    public readonly record struct Profile(float BaseM, float ThickM, float Type, float Ragged, float Wind, float Cirrus, float Towers);

    public static Profile TableProfile(int weather) => weather switch
    {
        1 => new(1800f, 900f, 0.45f, 0.30f, 8f, 0.60f, 0.00f),   // 晴
        2 => new(1400f, 2600f, 0.70f, 0.25f, 10f, 0.40f, 0.15f),   // 晴朗
        3 => new(1200f, 2200f, 0.25f, 0.35f, 12f, 0.15f, 0.00f),   // 多云
        4 => new(800f, 1200f, 0.05f, 0.20f, 5f, 0.10f, 0.00f),   // 雾
        5 => new(1600f, 1400f, 0.40f, 0.80f, 30f, 0.35f, 0.00f),   // 风
        6 => new(1400f, 1500f, 0.40f, 1.00f, 45f, 0.30f, 0.00f),   // 强风
        7 => new(900f, 2600f, 0.35f, 0.40f, 14f, 0.00f, 0.00f),   // 雨
        8 => new(1000f, 3000f, 0.55f, 0.50f, 14f, 0.10f, 0.30f),   // 阵雨
        9 => new(1100f, 5500f, 0.85f, 0.35f, 16f, 0.20f, 0.60f),   // 雷
        10 => new(1000f, 7000f, 0.90f, 0.40f, 18f, 0.10f, 0.80f),   // 雷暴
        11 => new(3000f, 800f, 0.20f, 0.70f, 25f, 0.20f, 0.00f),   // 尘暴
        12 => new(3000f, 800f, 0.20f, 0.70f, 25f, 0.20f, 0.00f),   // 沙暴
        13 => new(3200f, 700f, 0.30f, 0.40f, 6f, 0.30f, 0.00f),   // 热浪
        14 => new(3500f, 600f, 0.30f, 0.40f, 4f, 0.20f, 0.00f),   // 酷暑
        15 => new(1000f, 2900f, 0.15f, 0.20f, 8f, 0.00f, 0.00f),   // 雪
        16 => new(900f, 2700f, 0.20f, 0.60f, 30f, 0.00f, 0.00f),   // 暴雪
        _ => new(1400f, 2600f, 0.70f, 0.25f, 10f, 0.40f, 0.15f),   // 未知 → 当作"晴朗"
    };

    /// <summary>逐天气的密度倍率（原版 <c>Clouds.DensityOfWeather</c>，表里没有的就是 1）。</summary>
    private static float TableDensity(int weather) => weather switch
    {
        7 => 1.6f,
        8 => 1.3f,
        9 => 1.6f,
        10 => 2.0f,
        15 => 1.4f,
        16 => 1.8f,
        _ => 1f,
    };

    /// <summary>
    /// 天气 → 云量。原版两层的合成结果：先取 <c>Clouds.CoverOfWeather</c>，
    /// 再叠预设里用户自己调过的 <c>CloudsCoverOf</c>（1=0.0 2=0.35 3=0.8 7=0.96 8=0.98 9=1.0 14=0.02 15=1.0）。
    /// </summary>
    private static float CoverOf(int weather) => weather switch
    {
        1 => 0.00f,   // 晴（预设）
        2 => 0.35f,   // 晴朗（预设）
        3 => 0.80f,   // 多云（预设）
        4 => 0.55f,
        5 => 0.40f,
        6 => 0.55f,
        7 => 0.96f,   // 雨（预设）
        8 => 0.98f,   // 阵雨（预设）
        9 => 1.00f,   // 雷（预设）
        10 => 0.97f,
        11 => 0.50f,
        12 => 0.50f,
        13 => 0.10f,
        14 => 0.02f,   // 酷暑（预设）
        15 => 1.00f,   // 雪（预设）
        16 => 0.97f,
        _ => 0.50f,
    };

    /// <summary>"Middle clouds"：高积云 / 高层云 / 卷层云。原版 <c>Clouds.MidOfWeather</c>。</summary>
    private static (float Ac, float As, float Cc) TableMid(int weather) => weather switch
    {
        1 => (0.00f, 0.00f, 0.00f),
        2 => (0.35f, 0.00f, 0.00f),
        3 => (0.50f, 0.30f, 0.00f),
        5 => (0.30f, 0.00f, 0.00f),
        6 => (0.20f, 0.20f, 0.00f),
        7 => (0.00f, 0.80f, 0.00f),
        8 => (0.25f, 0.45f, 0.00f),
        9 => (0.30f, 0.50f, 0.00f),
        10 => (0.00f, 0.70f, 0.00f),
        11 => (0.00f, 0.40f, 0.00f),
        12 => (0.00f, 0.40f, 0.00f),
        13 => (0.10f, 0.00f, 0.00f),
        15 => (0.00f, 0.70f, 0.00f),
        16 => (0.00f, 0.80f, 0.00f),
        _ => (0.00f, 0.00f, 0.00f),
    };

    /// <summary>"Massive clouds in the sky zones" —— 只有这三张图把塔状云堆到云海高度。</summary>
    private static bool SkyZoneBase(int zone, out float baseM)
    {
        switch (zone)
        {
            case 401: baseM = -1700f; return true;   // 云海
            case 400: baseM = -1500f; return true;   // 翻云雾海
            case 961: baseM = -1500f; return true;   // 厄尔庇斯
            default: baseM = 0f; return false;
        }
    }

    /// <summary>月亮在云上的权重：太阳越低越亮（原版 <c>Clouds.NightWeight</c>）。</summary>
    public static float NightWeight(float skySunY)
    {
        if (!float.IsFinite(skySunY)) return 0f;
        var t = Math.Clamp((0.05f - skySunY) / 0.17f, 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    /// <summary>形状表 + 四项微调 → 真正写出去的七项（原版 <c>Clouds.Trimmed</c>）。</summary>
    public static Profile Trimmed(Profile p, float towersHeight, float ragged, float cirrus, float towersFar)
    {
        var th = F(towersHeight, 0.5f, 2f, 1f);
        return new Profile(
            F(p.BaseM, -500f, 10000f, 1500f),
            F(p.ThickM * (1f + (th - 1f) * Math.Clamp(p.Type, 0f, 1f)), 300f, 8000f, 1500f),
            F(p.Type, 0f, 1f, 0.5f),
            F(p.Ragged * F(ragged, 0f, 2f, 1f), 0f, 1f, 0.35f),
            F(p.Wind, 0f, 100f, 12f),
            F(p.Cirrus * F(cirrus, 0f, 2f, 1f), 0f, 1f, 0f),
            F(p.Towers * F(towersFar, 0f, 2f, 1f), 0f, 1f, 0f));
    }

    /// <summary>云堤在"全晴/全阴"附近收起来：0.25 表示云量 &lt;0.25 或 &gt;0.75 时整份强度都在（原版 <c>BanksEase</c>）。</summary>
    public static float BanksEase(float cover, float reach)
    {
        if (!float.IsFinite(cover)) return 1f;
        var r = Math.Clamp(float.IsFinite(reach) ? reach : BanksEaseReach, 0.05f, 0.5f);
        var k = Math.Clamp(cover, 0f, 1f);
        var a = Math.Clamp(k / r, 0f, 1f);
        var b = Math.Clamp((1f - k) / r, 0f, 1f);
        return a * a * (3f - 2f * a) * (b * b * (3f - 2f * b));
    }

    private static float F(float v, float lo, float hi, float def)
        => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : def;

    private bool Ensure()
    {
        if (ptr != null) return true;
        if (failed) return false;
        try
        {
            file = MemoryMappedFile.CreateOrOpen(MappingName, Bytes, MemoryMappedFileAccess.ReadWrite);
            view = file.CreateViewAccessor(0, Bytes, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            ptr = p;
            *(uint*)(ptr + FogMagic) = Magic;
            *(uint*)(ptr + FogVersion) = LayoutVersion;
            return true;
        }
        catch (Exception ex)
        {
            failed = true;
            Status = "打不开共享内存 Local\\Lightwarden.Atmos.v1：" + ex.Message;
            Plugin.Log.Warning("[LWLite] 体积云: " + Status);
            return false;
        }
    }

    /// <summary>每帧调一次。原版就是每帧写 —— 参数在这里算，缓动也在这里推进。</summary>
    public void Tick(float dt)
    {
        if (!Ensure()) return;

        AddonMinor = *(uint*)(ptr + FogAddonMinor);
        if (AddonMinor == 0)
        {
            // 内存是我们创建的、但 add-on 没来认领（+128 一直是 0）——它没在跑，写参数没有任何意义，
            // 更不该往一个没人管的映射里灌数据。直接停手，把原因说清楚。
            Status = "add-on 没在跑（Local\\Lightwarden.Atmos.v1 存在，但 +128 的版本号是 0）："
                   + "参数没写。确认 ReShade 里 Lightwarden add-on 已加载。";
            ReadBack();
            return;
        }

        var now = Environment.TickCount64;
        var on = On && !failed;
        var flags = BuildFlags(on);

        try
        {
            Step(dt);
            Publish(on, flags);
            lastOn = on;
            lastFlags = flags;
            lastWriteTick = now;
            Publishes++;
            Status = !on
                ? "关（add-on 里不再插入体积云）"
                : Rendering
                    ? $"在画（add-on {Ver(AddonMinor)}｜天气 {Weather}｜云量 {CoverSent:0.##}｜"
                      + $"底 {ShapeSent.BaseM:0} m / 厚 {ShapeSent.ThickM:0} m / 型 {ShapeSent.Type:0.00}｜"
                      + $"风速 {ShapeSent.Wind:0} m/s｜密度 {DensitySent:0.##}｜{Steps} 步｜"
                      + $"每帧全分辨率 {(Every ? "开" : "关")}）"
                    : "参数已写入，add-on 还没回报（若一直是这句：确认 ReShade 里 add-on 已加载）";
        }
        catch (Exception ex)
        {
            failed = true;
            Status = "写云参数失败：" + ex.Message;
            Plugin.Log.Error(ex, "[LWLite] 体积云: 写共享内存失败");
        }

        ReadBack();
    }

    private static string Ver(uint minor)
        => minor >= 10000 ? $"1.{minor / 100 - 100}.{minor % 100}" : minor.ToString();

    /// <summary>一帧的缓动：云量 / 密度按 20 s 时间尺度，形状表按 40 s smoothstep，中层云按 40 s。</summary>
    private void Step(float dt)
    {
        var d = Math.Clamp(dt, 0f, 1f);

        // 换区域 / 天气从"未知"变成已知时直接贴过去（原版的 snap）。不这么做，
        // 每次进新地图都要当着玩家的面用 20 秒把云"长"出来 —— 原版是会瞬间切好的。
        var snap = Zone != lastZone || (lastWeather < 0 && Weather > 0);
        lastZone = Zone;
        lastWeather = Weather;

        // ── 云量 + 密度（原版 Clouds.Step） ──
        var target = Math.Clamp(CoverOf(Weather) + CoverOffset, 0f, 1f);
        var dens = TableDensity(Weather);
        if (!started || float.IsNaN(CoverNow) || snap)
        {
            CoverNow = target;
            densityNow = dens;
            started = true;
        }
        else
        {
            var k = 1f - MathF.Exp(-d * 3f / CoverEaseSeconds);
            CoverNow += (target - CoverNow) * k;
            densityNow += (dens - densityNow) * k;
        }

        // ── 形状（原版 Clouds.StepShape） ──
        var t = TableProfile(Weather);
        if (!shapeStarted || snap)
        {
            Shape = shapeFrom = shapeTo = t;
            shapeProgress = 1f;
            shapeStarted = true;
            shapeWeather = Weather;
        }
        else if (Weather != shapeWeather)
        {
            // 只有换天气才重启过渡；同一天气每帧比较 record 会一直判等，40 s 就永远走不完。
            shapeFrom = Shape;
            shapeTo = t;
            shapeProgress = 0f;
            shapeWeather = Weather;
        }
        if (shapeProgress < 1f)
        {
            shapeProgress = Math.Min(1f, shapeProgress + d / ShapeEaseSeconds);
            var s = shapeProgress * shapeProgress * (3f - 2f * shapeProgress);
            var a = shapeFrom;
            var b = shapeTo;
            Shape = new Profile(
                a.BaseM + (b.BaseM - a.BaseM) * s,
                a.ThickM + (b.ThickM - a.ThickM) * s,
                a.Type + (b.Type - a.Type) * s,
                a.Ragged + (b.Ragged - a.Ragged) * s,
                a.Wind + (b.Wind - a.Wind) * s,
                a.Cirrus + (b.Cirrus - a.Cirrus) * s,
                a.Towers + (b.Towers - a.Towers) * s);
        }

        // ── 中层云（原版 Clouds.StepMid，指数、40 s） ──
        var m = TableMid(Weather);
        if (!midStarted || snap)
        {
            MidNow = m;
            midStarted = true;
        }
        else
        {
            var k = 1f - MathF.Exp(-d * 3f / ShapeEaseSeconds);
            MidNow = (
                MidNow.Ac + (m.Ac - MidNow.Ac) * k,
                MidNow.As + (m.As - MidNow.As) * k,
                MidNow.Cc + (m.Cc - MidNow.Cc) * k);
        }
    }

    private uint BuildFlags(bool on)
    {
        if (!on) return 0u;
        var f = 1u;                                   // bit0 总开关
        if (HideGame) f |= 2u;                        // bit1 遮住游戏自己的云
        if (Every) f |= 4u;                           // bit2 每帧全分辨率（关掉会按帧轮换更新，容易看见抖动）
        if (Types)
        {
            f |= 32u;                                 // bit5 云型（Types）—— 用逐天气形状表
            if (Cirrus) f |= 64u;                     // bit6 卷云
            if (Banks) f |= 128u;                     // bit7 云堤
        }
        f |= 2048u;                                   // bit11 卷云走真实高度（CirrusReal，预设里就是 True）
        if (Shadows && !SafeMode)
        {
            if (Moon) f |= 256u;                      // bit8 月光
            f |= 512u;                                // bit9 云影
        }
        // bit13 天区塔状云：只有云海/翻云雾海/厄尔庇斯才有，别处原版也不发
        if (SkyZoneBase(Zone, out _)) f |= 8192u;
        // bit15 中层云：参数在 WeatherLayers 区（+4028），属于另一块内存，SafeMode 下不碰
        if (Mid && !SafeMode) f |= 32768u;
        return f;
    }

    private void Publish(bool on, uint flags)
    {
        if (ptr == null) return;

        var seqPtr = (uint*)(ptr + CSeq);
        var seq = Volatile.Read(ref *seqPtr);
        if ((seq & 1u) != 0) seq++;
        Volatile.Write(ref *seqPtr, seq + 1);
        Thread.MemoryBarrier();

        *(uint*)(ptr + CVersion) = 1;
        *(ulong*)(ptr + CTick) = (ulong)Environment.TickCount64;
        *(uint*)(ptr + CFlags) = flags;

        if (on)
        {
            var cover = Math.Clamp(CoverNow, 0f, 1f);
            *(float*)(ptr + CCover) = cover;
            CoverSent = cover;

            // 形状：开了云型表就用逐天气的，否则回落到"一层板"兜底值
            var sh = Types
                ? Trimmed(Shape, TowersHeight, Ragged, CirrusAmount, TowersFar)
                : new Profile(986f, 1701f, 0.5f, 0.35f, 20f, 0f, 0f);
            ShapeSent = sh;

            var dens = Math.Clamp(densityNow * DensityMul, 0.25f, 4f);
            DensitySent = dens;

            *(float*)(ptr + CBase) = F(sh.BaseM, -500f, 10000f, 1500f);
            *(float*)(ptr + CThickness) = F(sh.ThickM, 100f, 8000f, 1500f);
            *(float*)(ptr + CSpeed) = F(sh.Wind, 0f, 100f, 12f);
            *(float*)(ptr + CWindDeg) = F(30f, -360f, 360f, 30f);
            *(float*)(ptr + CDensity) = dens;
            *(float*)(ptr + CSun) = F(Sun, 0f, 4f, 1f);
            *(float*)(ptr + CSky) = F(Sky, 0f, 4f, 1f);
            *(float*)(ptr + CReach) = 60000f;
            *(float*)(ptr + CFade) = F(FadeM, 1000f, 200000f, 30000f);
            *(float*)(ptr + CSize) = 3500f;
            *(float*)(ptr + CGlow) = 0.6f;

            // Steps 低 8 位 = 步数，高 24 位 = 天区塔状云参数（量 0.52 / 高 5.5 km / 云海高度）
            uint twBits = 0;
            if (SkyZoneBase(Zone, out var skyBase))
            {
                var twAmount = (uint)Math.Clamp(MathF.Round(0.52f * 255f), 0f, 255f);
                var twHeight = (uint)Math.Clamp(MathF.Round(5500f / 50f), 0f, 255f);
                // 底是负高度，add-on 存的是 -base/25
                var twBase = (uint)Math.Clamp(MathF.Round(-skyBase / 25f), 0f, 255f);
                twBits = (twAmount << 8) | (twHeight << 16) | (twBase << 24);
            }
            *(uint*)(ptr + CSteps) = (uint)Math.Clamp(Steps, 16, 128) | twBits;

            *(float*)(ptr + CKType) = F(sh.Type, 0f, 1f, 0.5f);
            *(float*)(ptr + CKRagged) = F(sh.Ragged, 0f, 1f, 0.35f);
            *(float*)(ptr + CKCirrus) = F(sh.Cirrus, 0f, 1f, 0f);
            *(float*)(ptr + CKCirrusH) = F(CirrusHeight, 2000f, 20000f, 9000f);
            *(float*)(ptr + CKBanks) = F(BanksAmount * BanksEase(cover, BanksEaseReach), 0f, 1f, 0f);
            *(float*)(ptr + CKTowers) = F(sh.Towers, 0f, 1f, 0f);

            if (Shadows && !SafeMode)
            {
                *(float*)(ptr + SMoon) = 1f;
                *(float*)(ptr + SNight) = NightWeight(SkySunY);
                *(float*)(ptr + SMoonLight) = 2f;
                *(float*)(ptr + SMoonFloor) = 0.35f;
                *(float*)(ptr + SShadow) = F(ShadowStrength, 0f, 1f, 1f);
                *(uint*)(ptr + SShadowSteps) = 24u;
                *(float*)(ptr + SShadowReach) = 12000f;
            }
            if (Mid && !SafeMode)
            {
                *(uint*)(ptr + SRays) = 0u;
                var k = Math.Clamp(MidAmount, 0f, 2f);
                var ac = (uint)Math.Clamp(MathF.Round(Math.Clamp(MidNow.Ac * k, 0f, 1f) * 255f), 0f, 255f);
                var asv = (uint)Math.Clamp(MathF.Round(Math.Clamp(MidNow.As * k, 0f, 1f) * 255f), 0f, 255f);
                var cc = (uint)Math.Clamp(MathF.Round(Math.Clamp(MidNow.Cc * k, 0f, 1f) * 255f), 0f, 255f);
                var h = (uint)Math.Clamp(MathF.Round(F(MidHeight, 1500f, 9000f, 4500f) / 50f), 0f, 255f);
                *(uint*)(ptr + MidPacked) = ac | (asv << 8) | (cc << 16) | (h << 24);
            }
        }

        Thread.MemoryBarrier();
        Volatile.Write(ref *seqPtr, seq + 2);
    }

    private void ReadBack()
    {
        if (ptr == null) return;
        try
        {
            AddonStatus = *(uint*)(ptr + CStatus);
            AddonSeq = *(uint*)(ptr + CASeq);
        }
        catch { }
    }

    /// <summary>关掉 add-on 里的云（写一次 Flags = 0，然后不再写）。</summary>
    public void Clear()
    {
        if (ptr == null) return;
        try
        {
            var seqPtr = (uint*)(ptr + CSeq);
            var seq = Volatile.Read(ref *seqPtr);
            if ((seq & 1u) != 0) seq++;
            Volatile.Write(ref *seqPtr, seq + 1);
            Thread.MemoryBarrier();
            *(uint*)(ptr + CFlags) = 0u;
            Thread.MemoryBarrier();
            Volatile.Write(ref *seqPtr, seq + 2);
        }
        catch { }
    }

    public void Dispose()
    {
        try { Clear(); } catch { }
        try
        {
            if (view != null)
            {
                if (ptr != null) view.SafeMemoryMappedViewHandle.ReleasePointer();
                view.Dispose();
            }
        }
        catch { }
        try { file?.Dispose(); } catch { }
        view = null;
        file = null;
        ptr = null;
    }
}
