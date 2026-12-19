using System;
using Newtonsoft.Json;

namespace LightwardenLite;

/// <summary>
/// 插件配置（v5）。
///
/// v4 的教训：**默认全关** 等于"装上去什么都没有"，用户只会得出"全都没生效"的结论。
/// 所以 v5 改成默认全开，但每一项都能在窗口里一键关掉、并且关掉后立刻回到游戏原样。
///
/// 只有两项功能，都是"写游戏自己的状态"，不是屏幕后处理：
///   1. 真实太阳方向 —— 钩游戏的光照交接，把打光方向改写成指向看得见的太阳（阴影跟着太阳走）；
///   2. 足部 IK —— 在游戏的 anim.update 钩子里解两骨 IK，脚落在台阶和斜坡上。
/// </summary>
[Serializable]
public sealed class Configuration : Dalamud.Configuration.IPluginConfiguration
{
    public int Version { get; set; } = 11;

    /// <summary>屏幕左上角状态牌。</summary>
    public bool ShowHud = true;

    // ── 真实太阳方向 ────────────────────────────────────────
    /// <summary>让阴影跟着天上那颗太阳走（改写 EnvManager+0x4F0 的光方向）。</summary>
    public bool EnableTrueSun = true;

    /// <summary>改写后的最低仰角（度）。游戏把太阳压得很高，抬高之后才有长影子。</summary>
    public float SunMinElevation = 15f;

    /// <summary>改写强度。0 = 完全不改（等于关），1 = 完全用天上太阳的方向。</summary>
    public float SunAmount = 1f;

    /// <summary>太阳滑行的时间常数（秒）。0 = 关（游戏按秒跳太阳时影子会一顿一顿）。</summary>
    public float SunSmoothSeconds = 0.35f;

    // ── 阴天与黄昏的光方向抬升（原版 Overcast） ──────────────
    /// <summary>阴天时把光方向往天顶抬，阴天不再像聚光灯斜射。云量查天气表。</summary>
    public bool EnableOvercastLift = true;

    /// <summary>抬升强度。0 = 不抬，1 = 按云量抬满。</summary>
    public float OvercastLiftAmount = 0.6f;

    /// <summary>抬到位后光方向至少离天顶多少度。完全垂直的光没有影子。</summary>
    public float OvercastLeastFromUp = 8f;

    /// <summary>黄昏额外抬升强度。0 = 关（默认，因为抬起来就等于放弃长影子）。</summary>
    public float DuskLiftStrength;

    /// <summary>太阳低于这个仰角算"黄昏"。</summary>
    public float DuskLiftBand = 20f;

    // ── 阴影图尺寸 ─────────────────────────────────────────
    /// <summary>把太阳的阴影图建得更大（在游戏自己的初始化里改尺寸参数，不自己造纹理）。</summary>
    public bool EnableShadowRes = true;

    /// <summary>太阳阴影图宽度。游戏原值 2048；3072 = 2.25 倍精度（5 级模块 → 3072×15360）。</summary>
    public int ShadowSunWidth = 3072;

    // ── 足部 IK ─────────────────────────────────────────────
    /// <summary>足部接地总开关。</summary>
    public bool EnableFootIk = true;

    /// <summary>同时处理附近的其他人 / NPC（最多 10 个，20 米内）。</summary>
    public bool FootIkOthers = true;

    /// <summary>走跑时也让脚找地面（关掉就只有站着才管）。</summary>
    public bool FootIkWalk = true;

    /// <summary>裙子跟着大腿轻微摆动（0 = 不管，1 = 完全跟随）。</summary>
    public float FootIkSkirt = 0.7f;

    /// <summary>表情动作里也接管（只在角色仍站直时）。</summary>
    public bool FootIkEmotes = true;

    /// <summary>脚贴合斜坡的侧倾。</summary>
    public bool FootIkRoll = true;

    /// <summary>膝盖快伸直时软一点，别出现"锁死"的僵直。</summary>
    public bool FootIkSoftKnee = true;

    /// <summary>诊断放大倍数：把修正量乘上去，好一眼看见到底动没动。正常用 1。</summary>
    public float FootIkDebugBoost = 1f;

    /// <summary>
    /// 响应速度倍率（1 = 原版数值）。&gt;1 更跟手，&lt;1 更绵软。
    /// 原版把这几个时间常数写死成 const，手感不对只能改代码；这里开个口子。
    /// </summary>
    public float FootIkResponse = 1f;

    /// <summary>地面读数去离群：人没动但射线读数突然跳很多时，先沿用上一帧（防止脚掌突然翘一下）。</summary>
    public bool FootIkRayFilter = false;

    /// <summary>
    /// 实验：用"两只脚打到的地面里最低的那个"当根地面之下的第二意见，让下台阶时身体跟着沉。
    /// 原版这一项来自 ReShade 送来的屏幕深度。**默认关** —— 它改动的是落脚判定的输入，
    /// 0.8.0 打开之后 IK 变味了，先关掉回到 0.7.2.1 那套已验证的手感。
    /// </summary>
    public bool FootIkRootSeen = false;

    /// <summary>
    /// 实验：低点判定（0.8.17.0，0.8.18.0 加悬空脚吸脚）。脚趾探到比脚后跟低很多的地面时，脚掌朝低点俯下去（最大 25°）；
    /// 站定时脚底地面低于根平面（含一只脚站在围栏/台阶上、另一只脚悬空）时，身体视觉高度按 Drop 压低、
    /// 这只脚伸腿吸到下方平台，另一只脚仍钉在原处（Position 不动）。
    /// 默认开：这一版的实验主题。当场对比旧行为：/lwlite ik low off。
    /// </summary>
    public bool FootIkLowGround = true;

    /// <summary>低点模式走路时身体下压可用的比例（相对 MaxDrop）。原版固定 0.4；0 = 压得最少，1 = 压到腿伸直前的极限。</summary>
    public float FootIkLowWalkShare = 0.75f;

    /// <summary>
    /// 低点模式：站立时低处脚（含悬空脚）被"吸"到下方地面的时间常数（秒，0.05~1.5）。
    /// 脚射线已加长到脚下 2.3 m；身体下压额度在低点模式下放宽到 MaxLift，按 Drop 把视觉高度（DrawOffset.Y）
    /// 压到腿够得着，同时这只脚按"低处地面 + 站立踝高"放置；另一只脚仍钉在原平面。越大越慢越柔。
    /// </summary>
    public float FootIkLowReachTime = 0.25f;

    /// <summary>游戏内足部扫描预览：真实碰撞三角形网格 + 脚底足迹采样 + 五条 IK 射线。默认开。</summary>
    public bool FootIkScanPreview = true;

    /// <summary>
    /// 精确地面：直接读取游戏 BGCollision 场景里的真实地面三角形，按脚底 4×3 足迹求支撑平面
    /// （参考 RagdollSystem / AdvancedRagdoll 的 WorldCollisionMesh）。关闭或收集失败时回退到射线。
    /// </summary>
    public bool FootIkExactMesh = true;

    // ── 台阶平滑 ───────────────────────────────────────────
    /// <summary>
    /// 上下楼梯时把 Position.Y 那一格一格的跳从画面上扣掉再补回（人走楼梯变平滑）。
    /// 同时也是足部 IK 的另一半：IK 算出的"身体要下沉多少"就写在这个偏移里。
    /// </summary>
    public bool EnableStepSmooth = true;

    /// <summary>补回台阶的时间常数（秒）。越小越硬、越快回位。</summary>
    public float StepSettle = 0.15f;

    /// <summary>单次当作"一台阶"的最大高度（米）。超过就当跳跃，直接放弃追赶。</summary>
    public float StepLargest = 0.7f;

    // ── 体积云（写 Lightwarden add-on 的共享内存） ─────────────
    //
    // 这不是我们自己画云 —— 云在 ReShade add-on 里（闭源），我们只把参数喂进
    // Local\Lightwarden.Atmos.v1。默认值全部取自原版插件出货预设（ShippedPresets）。
    //
    // v7 的教训：0.8.7/0.8.8 用「云底 986 / 厚 1701 / 速度 20」当云的样子 —— 那三项是
    // 原版「形状表关掉时」的兜底值，是最难看的一层板。原版默认开着形状表
    // （CloudsTypes = true），云底/厚度/云型/破碎度/风速/卷云/塔状全部逐天气查表。
    /// <summary>让 add-on 画体积云。</summary>
    public bool EnableClouds = true;

    /// <summary>把游戏自己那层平贴的云遮掉，只留体积云（不遮会叠在一起发灰）。</summary>
    public bool CloudHideGame = true;

    /// <summary>
    /// 按天气用形状表（原版 CloudsTypes）。**关掉就退回 986 m 一层板**，只剩排障价值。
    /// </summary>
    public bool CloudTypes = true;

    /// <summary>
    /// 密度**倍率**（原版 CloudsDensity，预设 1.7）。它乘在逐天气密度上（雨 1.6 / 雷暴 2.0 …），
    /// 不是绝对密度 —— 0.8.7 把它当绝对值写，云就厚成一堵墙。
    /// </summary>
    public float CloudDensity = 1.7f;

    /// <summary>每像素步进次数。越高越实、越吃显卡（预设 63，上限 128）。</summary>
    public int CloudSteps = 63;

    /// <summary>阳光对云的照明强度。</summary>
    public float CloudSun = 1.39f;

    /// <summary>天空对云的环境照明强度。</summary>
    public float CloudSky = 1.22f;

    /// <summary>云在多远开始淡出（公里，预设 59）。</summary>
    public float CloudFadeKm = 59f;

    /// <summary>在天气云量上整体加减（-1 ~ 1）。想让云更多就往上推。</summary>
    public float CloudCoverOffset;

    /// <summary>破碎度倍率（原版 CloudsRaggedness，预设 0.59）：0 边缘光滑，1 表定值，2 两倍破碎。</summary>
    public float CloudRagged = 0.59f;

    /// <summary>塔状云高度倍率（原版 CloudsTowersHeight）：只有雷雨/晴朗积云这类"长得高"的天气受影响。</summary>
    public float CloudTowersHeight = 1f;

    /// <summary>地平线方向的塔状云倍率（原版 CloudsTowersFar，预设 0.24）。</summary>
    public float CloudTowersFar = 0.24f;

    /// <summary>卷云（高薄云）。</summary>
    public bool CloudCirrus = true;

    /// <summary>卷云量倍率（预设 0.38）。</summary>
    public float CloudCirrusAmount = 0.38f;

    /// <summary>卷云高度（米，预设 15000）。</summary>
    public float CloudCirrusHeight = 15000f;

    /// <summary>云堤（深堆 + 大片空隙）。</summary>
    public bool CloudBanks = true;

    /// <summary>云堤强度（预设 0.6）。</summary>
    public float CloudBanksAmount = 0.6f;

    /// <summary>云投影（云的影子落在地上）。需要在"安全模式"关掉之后才生效。</summary>
    public bool CloudShadows = true;

    /// <summary>
    /// 每帧全分辨率（add-on 的 Flags bit4）。关着时 add-on 可能按帧轮换更新一部分像素，
    /// 快镜头下容易看见爬行 / 闪烁。默认开。
    /// </summary>
    public bool CloudEvery = true;

    /// <summary>
    /// 安全模式：只写 Clouds 自己那一段（+3760..3862），不碰云影（+2688）和中层云（+4028）。
    ///
    /// 布局是从 1.208.1 的源码抄的，而这台机器上的 add-on 是 1.207.3。Clouds 段自带 seq 协议、
    /// 写坏了 add-on 会整段丢弃；另外两块属于别的区，版本要是挪过位置就会踩到别人的字段。
    /// 所以默认只动 Clouds —— 等确认云真的出来了，再把它关掉。
    /// </summary>
    public bool CloudSafeMode = true;

    [JsonIgnore] public bool Experimental = false;

    // ── 盔甲（金属）反射 + 角色补光（写 add-on 的 Gear / CamLight 区） ─────────
    //
    // 这两块和体积云一样，渲染在 add-on 里，我们只喂参数。它们是**独立小区**、各有 seq 与回执，
    // 不是那块 2976 字节的大结构，所以风险低。默认值取自原版出货预设。

    /// <summary>盔甲金属反射（抛光 / 反射亮度 / 头发）。</summary>
    public bool EnableGear = true;

    /// <summary>抛光 0~1（预设 0.8）。金属更"磨过"。0 = 游戏自己的材质。</summary>
    public float GearPolish = 0.8f;

    /// <summary>反射亮度倍率 1~4（预设 1.28）。1 = 不加强。</summary>
    public float GearShine = 1.28f;

    /// <summary>头发抛光 0~1（预设 0.76）。</summary>
    public float HairPolish = 0.76f;

    /// <summary>
    /// 反射管线总开关（大结构里的 <c>ReflEnabled</c>）。
    ///
    /// 上面那几个参数只是"怎么画"，这个才是"画不画" —— 关着的时候 add-on 的反射通道根本不存在，
    /// 参数写得再对也没东西可读。它住在另一块 2976 字节的大结构里，和软阴影/AO/GI 共用一次整块发布，
    /// 所以我们是**读改写一位**（其余字段由原版插件每帧写成合法值），前提是原版插件在跑（§3.1k）。
    /// </summary>
    public bool GearReflection = true;

    // ── 角色部分（同一块 2976 B 大结构，各自只翻一位） ──────────────────────
    //
    // 这几项和装备反射是同一套：原版插件每帧把整块发布成合法状态，我们只翻开关位。
    // **强度/质量/半径这些数值不归我们管** —— 用的是你在原版 Lightwarden 里保存的值，
    // 因为它每帧都会把它们写进去。所以我们这边只有"开/关"，没有滑杆。
    //
    // 默认全关：每一项都会真的改画面（而且 AO/GI 那种还吃显卡），不该替你决定。

    /// <summary>皮肤次表面散射（大结构 <c>SkinEnabled</c>）。</summary>
    public bool SkinSubsurface;

    /// <summary>皮肤透光（<c>TransFlags</c> bit0）。</summary>
    public bool SkinTransmission;

    /// <summary>头发透光（<c>HairFlags</c> bit0）。</summary>
    public bool HairTransmission;

    /// <summary>角色胶囊阴影（<c>CapsuleFlags</c> bit0）—— 给角色身上补一层接触阴影。</summary>
    public bool CapsuleShadows;

    // ── 水面 ────────────────────────────────────────────────────────────────
    //
    // 和装备反射同一块 2976/3840 字节的大结构。开关是位（只翻一位，前提同 §3.1k），
    // 三个数值是浮点，原版每帧也会写 —— 所以数值默认**不接管**。

    /// <summary>水面反射总开关（<c>ReflWater</c>）。关着的时候水面只有游戏自己的反射。</summary>
    public bool WaterReflection = true;

    /// <summary>
    /// 接管水面数值（粗糙 / 清晰 / 波纹）。
    /// 打开后我们每帧写这三个浮点，原版写的会被我们覆盖 —— 所以默认关，只在你想调的时候开。
    /// </summary>
    public bool TakeWaterValues;

    /// <summary>水面粗糙度 0~1（0 = 镜面，原版默认 0.05）。</summary>
    public float WaterRough = 0.05f;

    /// <summary>水面清晰度 1~2000（越大越锐，原版默认 30）。</summary>
    public float WaterSharp = 30f;

    /// <summary>水面波纹 0~32（原版默认 4）。</summary>
    public float WaterRipple = 4f;

    /// <summary>让老装备的金属按新装备的方式算（预设开）。</summary>
    public bool OlderMetalLikeNewer = true;

    /// <summary>老材质的高光也吃新的太阳（旧装备的细分修正）。</summary>
    public bool OlderMetalSun;

    /// <summary>老材质补一点"裸露金属"的量（细分修正）。</summary>
    public bool OlderMetalBare;

    /// <summary>"裸露金属"补多少 0~1（预设 0.5）。</summary>
    public float OlderMetalBareAmount = 0.5f;

    /// <summary>老材质更锐利的高光（细分修正）。</summary>
    public bool OlderMetalSharp;

    /// <summary>老材质也吃灯光（细分修正）。</summary>
    public bool OlderMetalLamps;

    /// <summary>老材质也吃相机补光（细分修正）。</summary>
    public bool OlderMetalCamera;

    /// <summary>调试：把旧材质的金属量染成品红，用来看差多少。默认关。</summary>
    public bool GearMetalView;

    /// <summary>角色补光（只作用在角色身上，从你的视角打过去）。</summary>
    public bool EnableCamLight = true;

    /// <summary>白天补光 0~2（预设 0.53）。1 = 游戏自己的值。</summary>
    public float CamLight = 0.53f;

    /// <summary>夜里补光 0~2（预设 0.21）。</summary>
    public float CamLightNight = 0.21f;

    /// <summary>眼睛高光跟着补光一起变暗。</summary>
    public bool CamLightEyes = true;

    /// <summary>眼睛跟随的紧密度 0~1（预设 1）。</summary>
    public float CamLightEyesStrength = 1f;

    /// <summary>装备轮廓光跟着补光一起变暗。</summary>
    public bool GearRimFollow = true;

    /// <summary>装备轮廓光强度倍率 0~2（预设 1）。</summary>
    public float GearRim = 1f;

}
