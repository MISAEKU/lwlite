using System;
using System.Collections.Generic;
using System.IO.MemoryMappedFiles;
using System.Threading;

namespace LightwardenLite.Game;

/// <summary>
/// 共享内存 Local\Lightwarden.Atmos.v1 的访问器（只负责把映射打开、给出裸指针）。
///
/// 为什么单独抽出来：云、盔甲反射、角色补光是**三块独立的区**，各自有 seq 协议和 add-on 回执，
/// 但它们住在同一个 4096 字节映射里。每个子系统各开一次 CreateOrOpen 也能指向同一块内存，
/// 但会多出三份 Ensure/Dispose 代码和三条失败路径。这里统一一次。
///
/// 注意：这个类**不写 Magic / Version 头**（那是 AtmosClouds 认领内存时干的），也不清空任何东西。
/// </summary>
internal sealed unsafe class AtmosMap
{
    public const string MappingName = @"Local\Lightwarden.Atmos.v1";
    public const int Bytes = 4096;

    /// <summary>add-on 自己写进来的版本号（minor，20703 = 1.207.3）。0 = 没有 add-on 在跑。</summary>
    public const int AddonMinor = 128;

    private static AtmosMap? shared;
    private static string lastError = "";

    private MemoryMappedFile? file;
    private MemoryMappedViewAccessor? view;
    private byte* cached;
    private bool failed;

    public static string LastError => lastError;

    /// <summary>全进程共用一份。打不开就返回 null（失败会被记住，不会每帧重试打日志）。</summary>
    public static byte* Ptr
    {
        get
        {
            shared ??= new AtmosMap();
            return shared.Open();
        }
    }

    /// <summary>add-on 版本号；0 = 没在跑。</summary>
    public static uint AddonVer
    {
        get
        {
            var p = Ptr;
            return p == null ? 0u : *(uint*)(p + AddonMinor);
        }
    }

    private byte* Open()
    {
        if (cached != null) return cached;
        if (failed) return null;
        try
        {
            file = MemoryMappedFile.CreateOrOpen(MappingName, Bytes, MemoryMappedFileAccess.ReadWrite);
            view = file.CreateViewAccessor(0, Bytes, MemoryMappedFileAccess.ReadWrite);
            byte* p = null;
            view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
            cached = p + view.PointerOffset;
            return cached;
        }
        catch (Exception ex)
        {
            failed = true;
            lastError = ex.Message;
            Plugin.Log.Warning("[LWLite] 打开共享内存 Local\\Lightwarden.Atmos.v1 失败: " + ex.Message);
            return null;
        }
    }
}

/// <summary>
/// 盔甲（金属）反射 + 角色补光 —— 往 add-on 的共享内存里喂参数。
///
/// ## 这两块为什么能做
///
/// 和体积云一样：**渲染在 add-on 里（闭源），插件只喂参数**。原版对应用
/// <c>AtmosBridge.PublishGear</c> 和 <c>AtmosBridge.PublishCameraLight</c>，
/// 都是**独立的小区、自带 seq 奇偶协议、自带 add-on 回执**，和雾/云/天气层那些区互不相干。
///
/// ## 布局（SharedLayout.g.cs，逐字节照抄）
///
/// <code>
/// GearRefl（回执，只读）  272 Status      276 Counts（低 16 位 = 画了几个，高 16 位 = CPU 微秒）
/// Gear  （我们写）        280 Seq  284 Flags  288 Polish  292 Shine  296 HairPolish  300 OlderBare
/// CamLight（写 + 回执）   304 Seq  308 Flags  312 Scale  316 EyeScale
///                         320 Status 324 Counts 328 GameDiffuse 332 GameSpecular
///                         336 ScaleUsed 340 Shaders 344 SkinDiffuse 348 SkinSpecular
/// </code>
///
/// ## 关键语义：关掉时不是写 0
///
/// 原版把「不改变」写成特定值：Polish 0 / Shine 1 / Hair 0 / CameraLight 1。
/// 写 0 会让金属**全黑不反光**，写 1 才是"交回游戏自己的值"。这一点弄错就是"关掉反而更糟"。
///
/// ## 回执是唯一能证明它真在跑的凭据
///
/// `GearRefl.Status`：bit0 启动完成、bit1 这一帧画了装备、bit2 纹理建不出来、bit3 add-on 有这功能。
/// `CamLight.Status`：bit0 接管、bit2 有角色着色器在读、bit4 有皮肤、bit5 有眼睛、bit7 有装备轮廓光。
/// 没有回执 = 参数发出去了但没人接，别自己骗自己。
///
/// ## 还没做的（重要）
///
/// 「角色装备反射总开关」`refl` 不在这两块小区里，它在
/// <c>SharedBridge.PublishShadows</c> 那块 **2976 字节的大结构**（`FFXIVDofBridge.v1 + 256`，ShadowVersion 65）里，
/// 和角色阴影、GI、皮肤透光、头发透光共用一次整块发布。那必须**整块写**才合法（几十个字段全 0 是不合法的中间态），
/// 版本又是 65 而不是本机 add-on 的 1.207.3 —— 所以这一版只写 Gear / CamLight 两个小区，
/// 用回执判断总开关是不是活着。回执说「一个都没画」时，才需要考虑动那块大结构。
/// </summary>
internal sealed unsafe class AtmosGear : IDisposable
{
    // ── GearRefl（回执，只读） ──────────────────────────────────────────────
    private const int RStatus = 272;
    private const int RCounts = 276;

    // ── Gear（参数） ────────────────────────────────────────────────────────
    private const int GSeq = 280;
    private const int GFlags = 284;
    private const int GPolish = 288;
    private const int GShine = 292;
    private const int GHairPolish = 296;
    private const int GOlderBare = 300;

    // ── CamLight（参数 + 回执） ─────────────────────────────────────────────
    private const int CSeq = 304;
    private const int CFlags = 308;
    private const int CScale = 312;
    private const int CEyeScale = 316;
    private const int CStatus = 320;
    private const int CCounts = 324;
    private const int CGameDiffuse = 328;
    private const int CGameSpecular = 332;
    private const int CScaleUsed = 336;
    private const int CShaders = 340;
    private const int CSkinDiffuse = 344;
    private const int CSkinSpecular = 348;

    private byte* ptr;
    private bool failed;

    public string Status { get; private set; } = "未启动";
    public bool Attached => ptr != null;
    public long Publishes { get; private set; }

    // ── 参数（由 Plugin 从配置灌进来） ─────────────────────────────────────
    /// <summary>盔甲金属反射（Gear 区）。</summary>
    public bool On = true;
    /// <summary>抛光 0~1（预设 0.8）。0 = 保持游戏自己的材质。</summary>
    public float Polish = 0.8f;
    /// <summary>反射亮度倍率 1~4（预设 1.28）。1 = 不加强。</summary>
    public float Shine = 1.28f;
    /// <summary>头发抛光 0~1（预设 0.76）。</summary>
    public float Hair = 0.76f;
    /// <summary>调试视图：把旧材质的金属量染成品红。默认关。</summary>
    public bool MetalView;
    /// <summary>让老装备的金属按新装备的方式算（预设开）。</summary>
    public bool OlderMetal = true;
    public bool OlderSun;
    public bool OlderBare;
    public float OlderBareAmount;
    public bool OlderSharp;
    public bool OlderLamps;
    public bool OlderCamera;

    /// <summary>角色补光（CamLight 区）。</summary>
    public bool CamOn = true;
    /// <summary>白天补光 0~2（预设 0.53）。1 = 游戏自己的值。</summary>
    public float CamLight = 0.53f;
    /// <summary>夜里补光 0~2（预设 0.21）。</summary>
    public float CamLightNight = 0.21f;
    /// <summary>眼睛高光跟着补光变暗。</summary>
    public bool Eyes = true;
    /// <summary>眼睛跟随的紧密度 0~1。</summary>
    public float EyesStrength = 1f;
    /// <summary>装备轮廓光跟着补光变暗。</summary>
    public bool RimFollow = true;
    /// <summary>装备轮廓光强度倍率 0~2（预设 1）。</summary>
    public float Rim = 1f;

    /// <summary>夜的程度 0~1（由 Plugin 按太阳仰角算）。</summary>
    public float Night;

    // ── 回执 ───────────────────────────────────────────────────────────────
    public uint GearStatus { get; private set; }
    public int GearDrawn { get; private set; }
    public int GearMicros { get; private set; }
    public uint CamStatus { get; private set; }
    public int CamScaled { get; private set; }
    public int CamLeft { get; private set; }
    public float CamGameDiffuse { get; private set; } = float.NaN;
    public float CamGameSpecular { get; private set; } = float.NaN;
    public float CamScaleUsed { get; private set; } = float.NaN;
    public float CamSkinDiffuse { get; private set; } = float.NaN;
    public float CamSkinSpecular { get; private set; } = float.NaN;
    public uint CamShadersReading { get; private set; }
    public uint CamShadersDeclaring { get; private set; }

    /// <summary>最近一次发出去的补光值（夜晚插值之后）。</summary>
    public float CamLightSent { get; private set; } = 1f;

    /// <summary>add-on 有装备反射这套东西。</summary>
    public bool GearLive => (GearStatus & 8u) != 0;
    /// <summary>这一帧真的为重画装备算了反射。</summary>
    public bool GearDrawing => (GearStatus & 2u) != 0;

    private static float F(float v, float lo, float hi, float def)
        => float.IsFinite(v) ? Math.Clamp(v, lo, hi) : def;

    private bool Ensure()
    {
        if (ptr != null) return true;
        if (failed) return false;
        var p = AtmosMap.Ptr;
        if (p == null)
        {
            failed = true;
            Status = "打不开共享内存 Local\\Lightwarden.Atmos.v1：" + AtmosMap.LastError;
            return false;
        }
        ptr = p;
        return true;
    }

    /// <summary>每帧调一次（add-on 每帧读）。</summary>
    public void Tick()
    {
        if (!Ensure()) return;

        if (*(uint*)(ptr + AtmosMap.AddonMinor) == 0)
        {
            Status = "add-on 没在跑（+128 版本号为 0）：参数没写";
            ReadBack();
            return;
        }

        try
        {
            PublishGear(On);
            PublishCamLight(CamOn);
            Publishes++;
            ReadBack();
            Status = Describe();
        }
        catch (Exception ex)
        {
            failed = true;
            Status = "写参数失败：" + ex.Message;
            Plugin.Log.Error(ex, "[LWLite] 盔甲/角色补光: 写共享内存失败");
        }
    }

    private void PublishGear(bool on)
    {
        var seqPtr = (uint*)(ptr + GSeq);
        var seq = Volatile.Read(ref *seqPtr);
        if ((seq & 1u) != 0) seq++;
        Volatile.Write(ref *seqPtr, seq + 1);
        Thread.MemoryBarrier();

        var older = on && OlderMetal;
        var bare = older && OlderBare ? F(OlderBareAmount, 0f, 1f, 0f) : 0f;

        // bit0 / bit1 原版硬编码为 1，照抄
        *(uint*)(ptr + GFlags) = 1u | 2u
            | (on && MetalView ? 4u : 0u)
            | (older ? 8u : 0u)
            | (older && OlderSun ? 16u : 0u)
            | (bare > 0f ? 32u : 0u)
            | (older && OlderSharp ? 64u : 0u)
            | (older && OlderLamps ? 128u : 0u)
            | (older && OlderCamera ? 256u : 0u);

        // 关掉时写「不改变」值：0 / 1 / 0 —— 写 0 到 Shine 会让金属变全黑
        *(float*)(ptr + GPolish) = on ? F(Polish, 0f, 1f, 0.8f) : 0f;
        *(float*)(ptr + GShine) = on ? F(Shine, 1f, 4f, 1.28f) : 1f;
        *(float*)(ptr + GHairPolish) = on ? F(Hair, 0f, 1f, 0.76f) : 0f;
        *(float*)(ptr + GOlderBare) = bare;

        Thread.MemoryBarrier();
        Volatile.Write(ref *seqPtr, seq + 2);
    }

    private void PublishCamLight(bool on)
    {
        var seqPtr = (uint*)(ptr + CSeq);
        var seq = Volatile.Read(ref *seqPtr);
        if ((seq & 1u) != 0) seq++;
        Volatile.Write(ref *seqPtr, seq + 1);
        Thread.MemoryBarrier();

        // 白天 / 夜晚插值：原版 camLightNow = Lerp(CameraLight, CameraLightNight, night)
        var n = Math.Clamp(Night, 0f, 1f);
        var cam = on
            ? F(CamLight, 0f, 2f, 0.53f) * (1f - n) + F(CamLightNight, 0f, 2f, 0.21f) * n
            : 1f;
        cam = Math.Clamp(cam, 0f, 2f);
        CamLightSent = cam;

        // 眼睛：跟着补光变暗（原版 EyeScaleNow）= pow(cam, strength)
        var eyes = on && Eyes;
        var eyeScale = 1f;
        if (eyes)
        {
            var k = F(EyesStrength, 0f, 1f, 1f);
            eyeScale = cam <= 0f ? (k > 0f ? 0f : 1f) : MathF.Pow(cam, k);
            eyeScale = Math.Clamp(eyeScale, 0f, 2f);
        }

        // 装备轮廓光：跟随补光 × 强度（原版 RimScaleNow）
        var rim = Math.Clamp((RimFollow ? cam : 1f) * F(Rim, 0f, 2f, 1f), 0f, 2f);

        *(uint*)(ptr + CFlags) = (eyes ? 3u : 1u)
            | (on ? 4u | ((uint)MathF.Round(rim * (65535f / 2f)) << 16) : 0u);
        *(float*)(ptr + CScale) = cam;
        *(float*)(ptr + CEyeScale) = eyes ? eyeScale : 1f;

        Thread.MemoryBarrier();
        Volatile.Write(ref *seqPtr, seq + 2);
    }

    private void ReadBack()
    {
        if (ptr == null) return;
        GearStatus = Volatile.Read(ref *(uint*)(ptr + RStatus));
        var gc = Volatile.Read(ref *(uint*)(ptr + RCounts));
        GearDrawn = (int)(gc & 0xFFFFu);
        GearMicros = (int)(gc >> 16);

        CamStatus = Volatile.Read(ref *(uint*)(ptr + CStatus));
        var cc = Volatile.Read(ref *(uint*)(ptr + CCounts));
        CamScaled = (int)(cc & 0xFFFFu);
        CamLeft = (int)(cc >> 16);
        CamGameDiffuse = Volatile.Read(ref *(float*)(ptr + CGameDiffuse));
        CamGameSpecular = Volatile.Read(ref *(float*)(ptr + CGameSpecular));
        CamScaleUsed = Volatile.Read(ref *(float*)(ptr + CScaleUsed));
        var sh = Volatile.Read(ref *(uint*)(ptr + CShaders));
        CamShadersReading = sh & 0xFFFFu;
        CamShadersDeclaring = sh >> 16;
        var skin = (CamStatus & 16u) != 0;
        CamSkinDiffuse = skin ? Volatile.Read(ref *(float*)(ptr + CSkinDiffuse)) : float.NaN;
        CamSkinSpecular = skin ? Volatile.Read(ref *(float*)(ptr + CSkinSpecular)) : float.NaN;
    }

    /// <summary>盔甲反射这段人话 —— 位义照抄原版 GearReflStatusText。</summary>
    public string GearText()
    {
        if (ptr == null) return "没接上共享内存";
        var st = GearStatus;
        if ((st & 8u) == 0) return "add-on 没有装备反射（需要 1.0 以上）";
        if ((st & 4u) != 0) return "反射纹理建不出来（看 ReShade.log）：装备保持游戏自己的反射";
        if ((st & 1u) == 0) return "add-on 正在启动…";
        var text = (st & 2u) != 0
            ? $"这一帧为 {GearDrawn} 个装备做第二次绘制来算反射（{GearMicros / 1000.0:0.00} ms CPU）"
            : "这一帧一个都没画（视野里没角色，或 Lightwarden 的反射还没跑）";
        if ((st & 16u) != 0) text += "；有些角色的画法 Lightwarden 不接管，它们保持游戏自己的反射";
        return text;
    }

    /// <summary>角色补光这段人话 —— 位义照抄原版 CameraLightStatusText。</summary>
    public string CamText()
    {
        if (ptr == null) return "没接上共享内存";
        if ((CamStatus & 1u) == 0) return "add-on 还没接管（需要 1.15 以上）";
        if ((CamStatus & 4u) == 0) return "还没看到读这项的角色着色器（装完 add-on 要重启游戏）";
        if (CamScaled == 0 && CamLeft == 0) return $"目标 x{CamLightSent:0.00}；这一帧没画角色";
        var text = $"这一帧 {CamScaled} 个角色绘制在 x{CamScaleUsed:0.00}";
        if (CamGameDiffuse >= 0f)
            text += float.IsFinite(CamSkinDiffuse)
                ? $"（游戏自己的光 {CamGameDiffuse:0.00} / 高光 {CamGameSpecular:0.00}；皮肤 {CamSkinDiffuse:0.00} / {CamSkinSpecular:0.00}）"
                : $"（游戏自己的光 {CamGameDiffuse:0.00} / 高光 {CamGameSpecular:0.00}）";
        if (CamLeft > 0) text += $"，{CamLeft} 个仍用游戏的值";
        return text + "。";
    }

    private string Describe()
    {
        var parts = new List<string>(2);
        if (On) parts.Add($"盔甲 抛光 {Polish:0.00} / 反射 x{Shine:0.00} / 头发 {Hair:0.00}");
        if (CamOn) parts.Add($"角色补光 x{CamLightSent:0.00}" + (Eyes ? "（眼睛跟随）" : ""));
        return parts.Count == 0 ? "关（都交回游戏自己的值）" : string.Join("｜", parts);
    }

    public void Dispose()
    {
        // 关掉时把「不改变」值写回去，别让 add-on 卡在最后一次的数值上
        if (ptr != null)
        {
            try
            {
                PublishGear(false);
                PublishCamLight(false);
            }
            catch { }
        }
        ptr = null;
    }
}
