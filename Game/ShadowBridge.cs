using System;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Text;
using System.Threading;

namespace LightwardenLite.Game;

/// <summary>
/// <c>Local\FFXIVDofBridge.v1</c> 的大结构 —— **只读探针**。
///
/// ## 它是什么
///
/// 原版 Lightwarden 的插件和 add-on 之间有两块不同的共享内存：
///
///   - <c>Local\Lightwarden.Atmos.v1</c>（4096 B）：雾、体积云、中层云、盔甲反射（Gear 区 280..304）、
///     角色补光（CamLight 区 304..352）。每块小区自带 seq，可以只写一小段。
///   - <c>Local\FFXIVDofBridge.v1</c>（4096 B）：
///       · 偏移 0..128 —— 景深/太阳方向那套
///       · 偏移 128..256 —— 浅景深球体（Wf 区）
///       · **偏移 256..4096 —— 阴影大结构 3840 B**，其中**前 2976 B 是插件写的**，
///         后面是 add-on 把结果写回来的回执区。
///
/// 「角色装备反射总开关」<c>refl</c>、软阴影、AO/GI、皮肤/头发透光、角色预算，**全在这 2976 B 里**，
/// 而且原版是一整块一次写完（<c>SharedBridge.PublishShadows</c>，一百多个字段）。
///
/// ## 0.8.13 修正：只翻一位是合法的，前提是"别人刚把整块写成过合法值"
///
/// 一开始的判断是"必须整块写，挑一位写会得到原版从不产生的中间态"。这个判断只对了一半。
///
/// 本机实测（2026-12-12）：
///
///   - 原版 Lightwarden 插件 1.208.1 **装着并且在跑**（`PluginStates.Lightwarden = Loaded`），
///     它的总开关 `Enabled = false`，但它**每帧照样调 PublishShadows**，只是把各字段填成
///     "不改变"的那一支（`enabled: LwOn && config.SoftShadows` → false，`refl: LwOn && config.Refl` → false），
///     其余字段仍是它配置里的真实值。所以块里始终是**一个完整发布过的合法状态**。
///   - 我们的 OnTick **在原版之后跑** —— 证据是体积云：原版每帧往同一块 Atmos 内存写
///     `cloudsOn = false`，而我们写的云参数确实生效了。谁最后写谁说了算，我们是后者。
///
/// 于是在这个"刚被完整写过"的状态上只翻 <c>ReflEnabled</c> 一位，得到的状态原版自己也能产生
/// （就是它 `config.Refl` 从 false 变 true），**是合法的**，一百多个字段不用我们填。
///
/// 代价是这条路的三个前提，缺一不可 —— 所以 <see cref="SetRefl"/> 每次都先验：
/// magic 对、version 对、<c>PluginTick</c> 是新的（说明原版插件活着、块里的值是活的）。
/// 少一条就一个字节都不写，并把原因报出来。
///
/// <c>/lwlite dof</c> 给人看结论，<c>/lwlite dof dump</c> 把 2976 字节原样落盘。
/// </summary>
internal static unsafe class ShadowBridge
{
    public const string MappingName = @"Local\FFXIVDofBridge.v1";

    /// <summary>大结构在映射里的起点（原版 <c>MainLayout.Settings.RegionBase</c>）。</summary>
    private const int RegionOffset = 256;

    /// <summary>整块大小（原版 <c>MainLayout.Settings.RegionSize</c> = 3840，256 + 3840 = 4096）。</summary>
    private const int RegionSize = 3840;

    /// <summary>
    /// ★ 0.8.15 纠正：**2976 不是边界**。
    ///
    /// 原版 `SharedBridge` 里那句「add-on 0.70 会在插件的 2976 字节之后写 CPU 时间」被误读成了
    /// 「插件只写前 2976 字节」。实际按 `SharedLayout.g.cs` 的偏移表，插件写的字段一直排到
    /// **3836**（`FpDirt`），比如 `WetFlags` 在 3472、`RippleFlags` 在 3496、`WaterFlags` 在 2972 ——
    /// 全都在 2976 之后。add-on 的回执是**散落**在这 3840 字节里的若干字段（Status/Runs/Us），
    /// 不是一段连续区域。所以视图必须开满 3840，否则读到的「潮湿地面」永远是 0。
    /// </summary>
    private const int WriteBytes = RegionSize;

    /// <summary>'LWSH'。</summary>
    private const uint Magic = 0x4853574C;

    /// <summary>本机插件源码里的 <c>ShadowVersion</c>。add-on 版本 1.207.3 时对得上；换版本要重新核对。</summary>
    public const uint Version = 65;

    // ── 偏移（SharedLayout.g.cs → MainLayout.Settings，逐项照抄） ──────────

    private const int OffMagic = 0;
    private const int OffVersion = 4;
    private const int OffSequence = 8;
    private const int OffEnabled = 12;
    private const int OffSoftness = 16;
    private const int OffSharpest = 20;
    private const int OffMaxCaster = 24;
    private const int OffPcfTaps = 28;
    private const int OffSearchTaps = 32;
    private const int OffCompare = 36;
    private const int OffTemporal = 40;
    private const int OffSlopeBias = 44;
    private const int OffPluginTick = 48;
    private const int OffAddonStatus = 64;
    private const int OffReplaced = 68;
    private const int OffDraws = 72;
    private const int OffCompileFailed = 76;
    private const int OffAddonTick = 80;

    private const int OffAoEnabled = 112;
    private const int OffAoRuns = 144;
    private const int OffGiEnabled = 152;
    private const int OffGiRuns = 184;
    private const int OffReflEnabled = 192;
    private const int OffReflIntensity = 196;
    private const int OffReflQuality = 200;
    private const int OffReflRuns = 216;
    private const int OffReflSubst = 220;
    private const int OffSkinEnabled = 288;
    private const int OffSkinDraws = 304;
    private const int OffSkinStatus = 308;

    private const int OffAddonMinor = 1244;

    // ── 水面（0.8.15） ────────────────────────────────────────────────────
    private const int OffReflWater = 260;       // 0/1，水面反射总开关
    private const int OffWaterRuns = 264;       // add-on 回执：这一帧做了几次
    private const int OffWaterSubst = 268;      // add-on 回执：替补/跳过
    private const int OffWaterRough = 272;      // 0~1（原版默认 0.05）
    private const int OffWaterSharp = 280;      // 1~2000（原版默认 30）
    private const int OffWaterRipple = 284;     // 0~32（原版默认 4）
    private const int OffWaterHaze = 352;       // 0~4
    private const int OffWaterSky = 384;        // 0~4（0 = 关掉天空倒影）
    private const int OffWaterFlags = 2972;     // bit0 天空倒影记忆，bit8..15 天空纪元
    private const int OffPlanarFlags = 2944;    // 平面反射（多子位组合，这一版不碰）

    private const int OffCapsuleFlags = 2632;
    private const int OffCapsuleDrawn = 2648;
    private const int OffTransFlags = 2664;
    private const int OffTransDrawn = 2680;
    private const int OffHairFlags = 2696;
    private const int OffHairSemiDrawn = 2720;
    private const int OffHairDepthStatus = 2732;

    /// <summary>一次读到的全部事实。字段名和偏移一一对应，别在这个 struct 里做任何判断。</summary>
    internal struct Facts
    {
        public bool Exists;
        public string Error;
        public uint Magic, Version, Seq, Enabled;
        public float Softness, Sharpest, MaxCaster;
        public uint PcfTaps, SearchTaps, Compare, Temporal;
        public ulong PluginTick, AddonTick;
        public uint AddonStatus, AddonMinor, Replaced, Draws, CompileFailed;
        public uint AoEnabled, AoRuns, GiEnabled, GiRuns;
        public uint ReflEnabled, ReflQuality, ReflRuns, ReflSubst;
        public float ReflIntensity;
        public uint SkinEnabled, SkinDraws, SkinStatus;
        public uint CapsuleFlags, CapsuleDrawn, TransFlags, TransDrawn;
        public uint HairFlags, HairSemiDrawn, HairDepthStatus;
        public uint ReflWater, WaterRuns, WaterSubst, WaterFlags, PlanarFlags;
        public float WaterRough, WaterSharp, WaterRipple, WaterHaze, WaterSky;

        public bool MagicOk => Exists && Magic == ShadowBridge.Magic;
        public bool VersionOk => MagicOk && Version == ShadowBridge.Version;
    }

    /// <summary>只读打开、读事实。失败时 <see cref="Facts.Exists"/> = false，<see cref="Facts.Error"/> 有原因。</summary>
    public static Facts Read()
    {
        var f = new Facts();
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            try
            {
                // 只打开、不 CreateOrOpen —— 不存在就是不存在，不许我们先给它建一个空块出来。
                file = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            }
            catch (FileNotFoundException)
            {
                f.Error = "映射不存在";
                return f;
            }

            view = file.CreateViewAccessor(RegionOffset, RegionSize, MemoryMappedFileAccess.Read);
            byte* p = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            try
            {
                var b = p + view.PointerOffset;
                f.Exists = true;
                f.Magic = *(uint*)(b + OffMagic);
                f.Version = *(uint*)(b + OffVersion);
                f.Seq = *(uint*)(b + OffSequence);
                f.Enabled = *(uint*)(b + OffEnabled);
                f.Softness = *(float*)(b + OffSoftness);
                f.Sharpest = *(float*)(b + OffSharpest);
                f.MaxCaster = *(float*)(b + OffMaxCaster);
                f.PcfTaps = *(uint*)(b + OffPcfTaps);
                f.SearchTaps = *(uint*)(b + OffSearchTaps);
                f.Compare = *(uint*)(b + OffCompare);
                f.Temporal = *(uint*)(b + OffTemporal);
                f.PluginTick = *(ulong*)(b + OffPluginTick);
                f.AddonStatus = *(uint*)(b + OffAddonStatus);
                f.Replaced = *(uint*)(b + OffReplaced);
                f.Draws = *(uint*)(b + OffDraws);
                f.CompileFailed = *(uint*)(b + OffCompileFailed);
                f.AddonTick = *(ulong*)(b + OffAddonTick);

                f.AoEnabled = *(uint*)(b + OffAoEnabled);
                f.AoRuns = *(uint*)(b + OffAoRuns);
                f.GiEnabled = *(uint*)(b + OffGiEnabled);
                f.GiRuns = *(uint*)(b + OffGiRuns);
                f.ReflEnabled = *(uint*)(b + OffReflEnabled);
                f.ReflIntensity = *(float*)(b + OffReflIntensity);
                f.ReflQuality = *(uint*)(b + OffReflQuality);
                f.ReflRuns = *(uint*)(b + OffReflRuns);
                f.ReflSubst = *(uint*)(b + OffReflSubst);
                f.SkinEnabled = *(uint*)(b + OffSkinEnabled);
                f.SkinDraws = *(uint*)(b + OffSkinDraws);
                f.SkinStatus = *(uint*)(b + OffSkinStatus);

                f.AddonMinor = *(uint*)(b + OffAddonMinor);

                f.CapsuleFlags = *(uint*)(b + OffCapsuleFlags);
                f.CapsuleDrawn = *(uint*)(b + OffCapsuleDrawn);
                f.TransFlags = *(uint*)(b + OffTransFlags);
                f.TransDrawn = *(uint*)(b + OffTransDrawn);
                f.ReflWater = *(uint*)(b + OffReflWater);
                f.WaterRuns = *(uint*)(b + OffWaterRuns);
                f.WaterSubst = *(uint*)(b + OffWaterSubst);
                f.WaterRough = *(float*)(b + OffWaterRough);
                f.WaterSharp = *(float*)(b + OffWaterSharp);
                f.WaterRipple = *(float*)(b + OffWaterRipple);
                f.WaterHaze = *(float*)(b + OffWaterHaze);
                f.WaterSky = *(float*)(b + OffWaterSky);
                f.WaterFlags = *(uint*)(b + OffWaterFlags);
                f.PlanarFlags = *(uint*)(b + OffPlanarFlags);

                f.HairFlags = *(uint*)(b + OffHairFlags);
                f.HairSemiDrawn = *(uint*)(b + OffHairSemiDrawn);
                f.HairDepthStatus = *(uint*)(b + OffHairDepthStatus);
            }
            finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
        }
        catch (Exception ex)
        {
            f.Exists = false;
            f.Error = ex.GetType().Name + " " + ex.Message;
        }
        finally
        {
            try { view?.Dispose(); } catch { }
            try { file?.Dispose(); } catch { }
        }
        return f;
    }

    private static Facts cached;
    private static long cachedAt;

    /// <summary>
    /// 给 UI 用的带缓存的读（默认 1 秒一次）。
    /// 每帧开一次映射不难，但没必要 —— 这块结构的变化以秒计，不是以帧计。
    /// </summary>
    public static Facts ReadCached(int ms = 1000)
    {
        var now = Environment.TickCount64;
        // 连"映射不存在"也要缓存住：否则没有 add-on 时每帧抛一次 FileNotFoundException。
        // 1 秒重试一次，add-on 后来起来了也能自己认出来。
        if (cachedAt != 0 && now - cachedAt < ms) return cached;
        cached = Read();
        cachedAt = now;
        return cached;
    }

    // ── 写入：只改 ReflEnabled 一位 ────────────────────────────────────────
    //
    // 为什么这一位可以只改一位、而整块不行：
    //
    // 原版插件**每帧**都会调一次 PublishShadows，把整块字段全部写成它自己配置里的合法值 ——
    // 也就是说，我们读到这块内存的时候，它已经是一个"刚被完整发布过"的合法状态。
    // 在这个状态上只翻 ReflEnabled 一位，得到的状态**原版也能产生**（就是 config.Refl 从 false 变 true），
    // 所以它是合法的；那一百多个字段不需要我们填。
    //
    // 但这依赖两个前提，缺一不可，所以下面每一条都做了检查、不满足就一个字都不写：
    //   1. magic / version 对得上（字段位置可信）
    //   2. PluginTick 是新的（原版插件在跑，块里的值是活的而不是上次残留）
    //
    // 顺带一个时序事实（已实测确认）：我们的 OnTick 在原版之后跑。证据是体积云 ——
    // 原版每帧都往同一块 Atmos 内存写 cloudsOn=false，而我们写的云参数确实生效了。
    // 所以"谁最后写谁说了算"这条链上，我们是后者。

    private static MemoryMappedFile? wFile;
    private static MemoryMappedViewAccessor? wView;
    private static byte* wPtr;
    private static string? wError;
    private static long wRetryAt;

    private static byte* EnsureWrite()
    {
        if (wPtr != null) return wPtr;
        var now = Environment.TickCount64;
        if (wError != null && now < wRetryAt) return null;
        try
        {
            wFile = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            wView = wFile.CreateViewAccessor(RegionOffset, WriteBytes, MemoryMappedFileAccess.ReadWrite);
            byte* q = null;
            wView.SafeMemoryMappedViewHandle.AcquirePointer(ref q);
            wPtr = q + wView.PointerOffset;
            wError = null;
            return wPtr;
        }
        catch (FileNotFoundException)
        {
            wError = "没有映射（add-on 没在跑）";
        }
        catch (Exception ex)
        {
            wError = "打开映射失败：" + ex.GetType().Name + " " + ex.Message;
        }
        wRetryAt = now + 5000;   // add-on 可能后起来，5 秒后再试，不要每帧抛异常
        return null;
    }

    /// <summary>一次写入尝试的结果。<see cref="Why"/> 为空表示这一帧值是对的。</summary>
    internal struct BitWrite
    {
        /// <summary>这一帧内存里的值已经是我们要的（写成功，或本来就是）。</summary>
        public bool Ok;
        /// <summary>本来就是这个值，没有真的动 seq。</summary>
        public bool Idle;
        public uint Before, After;
        public string Why;

        public string Text(string what)
            => Ok
                ? (Idle ? $"{what} 已经是 {After}，没动 seq" : $"{what} 已写 {Before} → {After}")
                : $"{what} 未写：" + (Why.Length > 0 ? Why : "还没试过");
    }

    /// <summary>
    /// 三道门槛 + seq 偶数检查。全过返回 null 并把指针/序号带出去；否则返回原因，调用方**一个字节都不要写**。
    /// </summary>
    private static string? Gate(out byte* p, out uint seq)
    {
        seq = 0;
        p = EnsureWrite();
        if (p == null) return wError ?? "没有映射";

        var magic = Volatile.Read(ref *(uint*)(p + OffMagic));
        if (magic != Magic) return $"magic 0x{magic:X8} 不是 'LWSH'，这块内存不归 Lightwarden";

        var ver = Volatile.Read(ref *(uint*)(p + OffVersion));
        if (ver != Version) return $"version {ver}，本机按 {Version} 写的 —— 字段顺序不可信，不写";

        var tick = Volatile.Read(ref *(ulong*)(p + OffPluginTick));
        var now = (ulong)Environment.TickCount64;
        if (tick == 0 || now - tick > 1000)
            return "原版插件没在维护这块结构（心跳过期），其余字段可能是残值，不写";

        seq = Volatile.Read(ref *(uint*)(p + OffSequence));
        if ((seq & 1u) != 0) return "原版插件正在写（seq 是奇数），这一帧跳过";
        return null;
    }

    /// <summary>
    /// 只翻一个 32 位字段里的 <paramref name="mask"/> 位。
    ///
    /// 每次调用都先过 <see cref="Gate"/>；不过就**原样返回、一个字节都不写**。
    /// 这三道不是形式主义 —— 它们是"只翻一位合法"这个结论的全部前提（见类注释）。
    /// </summary>
    public static BitWrite SetBit(int offset, uint mask, bool on)
    {
        var r = new BitWrite { Why = "" };
        var why = Gate(out var p, out var seq);
        if (why != null)
        {
            r.Why = why;
            return r;
        }

        r.Before = Volatile.Read(ref *(uint*)(p + offset));
        var want = on ? (r.Before | mask) : (r.Before & ~mask);
        if (r.Before == want)
        {
            r.Ok = true;
            r.Idle = true;
            r.After = r.Before;
            return r;
        }

        Volatile.Write(ref *(uint*)(p + OffSequence), seq + 1u);
        Thread.MemoryBarrier();
        Volatile.Write(ref *(uint*)(p + offset), want);
        Thread.MemoryBarrier();
        Volatile.Write(ref *(uint*)(p + OffSequence), seq + 2u);

        r.After = Volatile.Read(ref *(uint*)(p + offset));
        r.Ok = r.After == want;
        if (!r.Ok) r.Why = $"写完回读是 0x{r.After:X8}，不是 0x{want:X8}";
        return r;
    }

    /// <summary>
    /// 一次浮点写入的结果。浮点没有"位"，所以只有成功/空闲/原因。
    /// </summary>
    internal struct ValueWrite
    {
        public bool Ok;
        public bool Idle;
        public string Why;

        public string Text(string what)
            => Ok ? (Idle ? $"{what} 已经是目标值，没动 seq" : $"{what} 已写入")
                  : $"{what} 未写：" + (Why.Length > 0 ? Why : "还没试过");
    }

    /// <summary>
    /// 写水面那三个浮点（粗糙 / 清晰 / 波纹）。
    ///
    /// 和位写入的区别：这三个是**数值**，原版每帧也会写它们（来自你在原版里保存的设置）。
    /// 所以这条路只有在你打开「接管水面数值」时才走 —— 否则两边都在写同一份参数，
    /// 谁最后写谁赢，画面就会随加载顺序变。
    /// </summary>
    public static ValueWrite SetWaterValues(float rough, float sharp, float ripple)
    {
        var r = new ValueWrite { Why = "" };
        var why = Gate(out var p, out var seq);
        if (why != null)
        {
            r.Why = why;
            return r;
        }

        // 夹取范围照抄原版 PublishShadows 里的 R(...)
        static float R(float v, float lo, float hi, float def) => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : def;
        rough = R(rough, 0f, 1f, 0.05f);
        sharp = R(sharp, 1f, 2000f, 30f);
        ripple = R(ripple, 0f, 32f, 4f);

        var curRough = Volatile.Read(ref *(float*)(p + OffWaterRough));
        var curSharp = Volatile.Read(ref *(float*)(p + OffWaterSharp));
        var curRipple = Volatile.Read(ref *(float*)(p + OffWaterRipple));
        if (MathF.Abs(curRough - rough) < 1e-4f && MathF.Abs(curSharp - sharp) < 1e-3f && MathF.Abs(curRipple - ripple) < 1e-3f)
        {
            r.Ok = true;
            r.Idle = true;
            return r;
        }

        Volatile.Write(ref *(uint*)(p + OffSequence), seq + 1u);
        Thread.MemoryBarrier();
        Volatile.Write(ref *(float*)(p + OffWaterRough), rough);
        Volatile.Write(ref *(float*)(p + OffWaterSharp), sharp);
        Volatile.Write(ref *(float*)(p + OffWaterRipple), ripple);
        Thread.MemoryBarrier();
        Volatile.Write(ref *(uint*)(p + OffSequence), seq + 2u);

        r.Ok = MathF.Abs(Volatile.Read(ref *(float*)(p + OffWaterRough)) - rough) < 1e-4f;
        if (!r.Ok) r.Why = "写完回读不一致（可能被原版覆盖了）";
        return r;
    }

    /// <summary>装备反射总开关（<c>ReflEnabled</c>，整字只有这一位）。</summary>
    public static BitWrite SetRefl(bool on) => SetBit(OffReflEnabled, 1u, on);

    /// <summary>水面反射总开关（<c>ReflWater</c>，整字只有这一位）。</summary>
    public static BitWrite SetWaterRefl(bool on) => SetBit(OffReflWater, 1u, on);

    /// <summary>皮肤次表面（<c>SkinEnabled</c>）。</summary>
    public static BitWrite SetSkin(bool on) => SetBit(OffSkinEnabled, 1u, on);

    /// <summary>皮肤透光（<c>TransFlags</c> 的 bit0）。</summary>
    public static BitWrite SetSkinTrans(bool on) => SetBit(OffTransFlags, 1u, on);

    /// <summary>
    /// 头发透光（<c>HairFlags</c> 的 bit0；bit1 边缘对齐、bit2 深度、bit4 发梢阴影都没动）。
    /// 注意这个字还同时装着"深度不抖"的 256/512/1024 位和 bit16..23 的量化量 —— 所以必须读改写，
    /// 不能整字覆盖，否则会顺手把它们清掉。
    /// </summary>
    public static BitWrite SetHairTrans(bool on) => SetBit(OffHairFlags, 1u, on);

    /// <summary>角色胶囊阴影（<c>CapsuleFlags</c> 的 bit0；bit1 是"只画胶囊"对照模式，不开）。</summary>
    public static BitWrite SetCapsules(bool on) => SetBit(OffCapsuleFlags, 1u, on);

    /// <summary>tick 距今多久。0 = 从来没写过。</summary>
    public static string AgeText(ulong tick)
    {
        if (tick == 0) return "0（从没写过）";
        var now = (ulong)Environment.TickCount64;
        var d = now >= tick ? now - tick : 0;
        return d < 1500 ? $"{d} ms 前（还在写）" : $"{d / 1000.0:0.0} 秒前（已经没人写了）";
    }

    /// <summary>add-on 版本号（minor）→ "1.207.3"。0 = 没跑。</summary>
    public static string VersionText(uint minor)
        => minor == 0 ? "没在跑" : minor >= 10000 ? $"1.{minor / 100 - 100}.{minor % 100}" : $"0.{minor / 100}.{minor % 100}";

    /// <summary>
    /// <c>AddonStatus</c> 的位义 —— 照抄原版 <c>SharedBridge.ShadowStatus</c> 的注释：
    /// 0 没看到 / 1 等待 / 2 已替换但空闲 / 3 正在工作 / 4 着色器编译失败 / 5 游戏着色器变了。
    ///
    /// 注意原版判 0 是**先看心跳**：`AddonTick` 为 0 或超过 1000 ms 没更新就一律算 0，
    /// 不管存的 status 是多少 —— 所以这里也必须先判心跳，不能直接读那 4 个字节。
    /// </summary>
    public static string ShadowStatusText(Facts f)
    {
        if (f.AddonTick == 0) return "add-on 没在跑（心跳为 0）";
        var age = (ulong)Environment.TickCount64 - f.AddonTick;
        if (age > 1000) return $"add-on 没在跑（心跳停了 {age / 1000.0:0.0} 秒）";
        return f.AddonStatus switch
        {
            0 => "没看到",
            1 => "在等（接管了但还没开始）",
            2 => "已替换但空闲",
            3 => "正在工作",
            4 => "着色器编译失败（看 ReShade.log）",
            5 => "游戏着色器变了（add-on 需要更新）",
            _ => $"未知状态 {f.AddonStatus}",
        };
    }

    /// <summary>给人看的结论（<c>/lwlite dof</c>）。</summary>
    public static string Describe()
    {
        var f = Read();
        var sb = new StringBuilder();

        if (!f.Exists)
        {
            sb.AppendLine($"没有打开 {MappingName}：{f.Error}");
            sb.AppendLine("→ add-on 没在跑（ReShade 没带 add-on 支持，或 game\\Lightwarden.addon64 没加载）。");
            sb.AppendLine("  看 game\\ReShade.log 里有没有 Lightwarden 的记录。没有 add-on，这块结构里写什么都没人看。");
            return sb.ToString();
        }

        sb.AppendLine($"{MappingName} +{RegionOffset}：{RegionSize} B（插件写的字段一直排到 3836，add-on 的回执散落其中）");
        sb.AppendLine($"  magic=0x{f.Magic:X8}{(f.Magic == Magic ? "（'LWSH'）" : "（期望 0x4853574C）")}"
                    + $"｜version={f.Version}{(f.Version == Version ? "（与本机插件一致）" : $"（本机插件按 {Version} 写，**对不上**）")}"
                    + $"｜seq={f.Seq}");

        if (!f.MagicOk)
        {
            sb.AppendLine();
            sb.AppendLine("→ magic 不对：这块内存不是 Lightwarden 写的。要么是本插件先建的空块（我们这边只读，没建），");
            sb.AppendLine("  要么是别的 add-on 占了同名映射。**不要往这里写任何东西。**");
            return sb.ToString();
        }

        sb.AppendLine($"  add-on：版本 {f.AddonMinor}（{VersionText(f.AddonMinor)}）｜status=0x{f.AddonStatus:X8}：{ShadowStatusText(f)}"
                    + $"｜addon 心跳 {AgeText(f.AddonTick)}");
        sb.AppendLine($"  插件心跳：{AgeText(f.PluginTick)}");
        sb.AppendLine();

        if (!f.VersionOk)
        {
            sb.AppendLine("→ 版本号对不上。magic/version/seq/enabled 这几个字段的位置历来没变过，");
            sb.AppendLine("  但这之后的字段顺序**可能**动过 —— 所以到此为止，只报告，不解释后面的值。");
            sb.AppendLine("  要往前推进，需要拿到与你 add-on 版本同期的 SharedLayout.g.cs 再核一遍偏移。");
            return sb.ToString();
        }

        sb.AppendLine($"阴影：{(f.Enabled != 0 ? "开" : "关")}｜软度 {f.Softness:0.00}｜最锐 {f.Sharpest:0.00}｜最远投射 {f.MaxCaster:0} m"
                    + $"｜PCF {f.PcfTaps} 抽｜搜索 {f.SearchTaps} 抽｜对比 {(f.Compare != 0 ? "开" : "关")}｜时域 {(f.Temporal != 0 ? "开" : "关")}");
        sb.AppendLine($"  回执：替换 {f.Replaced}｜本帧画 {f.Draws}｜着色器编译失败 {f.CompileFailed}");
        sb.AppendLine();

        sb.AppendLine("── 角色相关的四个开关（就是这一轮要接的东西）──");
        sb.AppendLine($"  装备反射 refl   ：{(f.ReflEnabled != 0 ? "开" : "关")}｜x{f.ReflIntensity:0.00}｜质量 {f.ReflQuality}"
                    + $"｜画了 {f.ReflRuns}｜替代 {f.ReflSubst}");
        sb.AppendLine($"  环境光遮蔽 ao   ：{(f.AoEnabled != 0 ? "开" : "关")}｜跑 {f.AoRuns}");
        sb.AppendLine($"  全局光照 gi     ：{(f.GiEnabled != 0 ? "开" : "关")}｜跑 {f.GiRuns}");
        sb.AppendLine($"  皮肤次表面 skin ：{(f.SkinEnabled != 0 ? "开" : "关")}｜画 {f.SkinDraws}｜status=0x{f.SkinStatus:X8}");
        sb.AppendLine($"  角色胶囊 capsule：flags=0x{f.CapsuleFlags:X8}｜画 {f.CapsuleDrawn}");
        sb.AppendLine($"  透光 trans      ：flags=0x{f.TransFlags:X8}｜画 {f.TransDrawn}");
        sb.AppendLine($"  头发 hair       ：flags=0x{f.HairFlags:X8}｜半透 {f.HairSemiDrawn}｜深度 status={f.HairDepthStatus}");
        sb.AppendLine();

        // ── 结论 ──
        sb.AppendLine("── 结论 ──");
        var stale = f.PluginTick == 0
                    || (ulong)Environment.TickCount64 - f.PluginTick > 2000;
        if (stale)
        {
            sb.AppendLine("插件心跳停了：**原版 Lightwarden 插件不在跑**，这块结构里是上一次发布留下的残值。");
            sb.AppendLine("→ 我们一个字都不写。只翻一位也没用：其余字段没人更新，翻转之后的状态是过期组合。");
            sb.AppendLine("  这时要做装备反射，只能我们整块发布一次（一百多个字段全填合法值）。");
        }
        else
        {
            sb.AppendLine("插件心跳是新的：原版 Lightwarden 插件在跑，它每帧把整块发布一次 —— 所以我们读到的");
            sb.AppendLine("永远是「刚被完整写过」的合法状态，在这个状态上只翻 ReflEnabled 一位是合法的（0.8.13 起就这么做）。");
            sb.AppendLine("而且我们的 OnTick 在它之后跑（体积云已经证明这个顺序：它每帧写 cloudsOn=false，我们的云照样生效），");
            sb.AppendLine("所以这一帧翻的位会被 add-on 看到，不会「下一帧被它改回去」。");
        }

        if (f.VersionOk && f.ReflEnabled != 0 && f.ReflRuns == 0)
            sb.AppendLine("另外：refl 是开的但这一帧一个都没画 —— 通常是角色没进视野、预算为 0，或者反射着色器没编出来。");

        return sb.ToString();
    }

    /// <summary>
    /// 把插件那 2976 字节原样落盘（十六进制 + 命名表）。
    /// 只读，不碰内存。给的是"贴给我看"用的东西，不是配置。
    /// </summary>
    public static string Dump()
    {
        var f = Read();
        if (!f.Exists)
            return $"没有打开 {MappingName}（{f.Error}）—— 没有 add-on 就没有可 dump 的东西。";

        byte[] bytes = new byte[RegionSize];
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;
        try
        {
            file = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
            view = file.CreateViewAccessor(RegionOffset, RegionSize, MemoryMappedFileAccess.Read);
            view.ReadArray(0, bytes, 0, RegionSize);
        }
        catch (Exception ex)
        {
            return "读取失败：" + ex.GetType().Name + " " + ex.Message;
        }
        finally
        {
            try { view?.Dispose(); } catch { }
            try { file?.Dispose(); } catch { }
        }

        var sb = new StringBuilder();
        sb.AppendLine("===== Local\\FFXIVDofBridge.v1 阴影大结构（插件侧 2976 B）=====");
        sb.AppendLine($"时间 {DateTime.Now:yyyy-MM-dd HH:mm:ss}｜magic=0x{f.Magic:X8}｜version={f.Version}｜seq={f.Seq}");
        sb.AppendLine();
        sb.AppendLine("── 命名字段 ──");
        sb.AppendLine($"Enabled={f.Enabled} Softness={f.Softness:0.####} Sharpest={f.Sharpest:0.####} MaxCaster={f.MaxCaster:0.###}");
        sb.AppendLine($"PcfTaps={f.PcfTaps} SearchTaps={f.SearchTaps} Compare={f.Compare} Temporal={f.Temporal}");
        sb.AppendLine($"PluginTick={f.PluginTick} AddonTick={f.AddonTick} AddonStatus=0x{f.AddonStatus:X8} AddonMinor={f.AddonMinor}");
        sb.AppendLine($"ReflEnabled={f.ReflEnabled} ReflIntensity={f.ReflIntensity:0.####} ReflQuality={f.ReflQuality} ReflRuns={f.ReflRuns}");
        sb.AppendLine($"AoEnabled={f.AoEnabled} AoRuns={f.AoRuns} GiEnabled={f.GiEnabled} GiRuns={f.GiRuns}");
        sb.AppendLine($"SkinEnabled={f.SkinEnabled} SkinDraws={f.SkinDraws} SkinStatus=0x{f.SkinStatus:X8}");
        sb.AppendLine($"CapsuleFlags=0x{f.CapsuleFlags:X8} TransFlags=0x{f.TransFlags:X8} HairFlags=0x{f.HairFlags:X8}");
        sb.AppendLine();
        sb.AppendLine("── 原始字节（每行 16 B，偏移相对 +256）──");
        for (var i = 0; i < bytes.Length; i += 16)
        {
            sb.Append(i.ToString("X4")).Append(": ");
            for (var j = 0; j < 16 && i + j < bytes.Length; j++)
                sb.Append(bytes[i + j].ToString("X2")).Append(' ');
            sb.AppendLine();
        }

        try
        {
            var dir = Plugin.PluginInterface.ConfigDirectory.FullName;
            var path = Path.Combine(dir, "dof-structure.txt");
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(false));
            return path;
        }
        catch (Exception ex)
        {
            return "写文件失败：" + ex.GetType().Name + " " + ex.Message;
        }
    }
}
