using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightwardenLite.Character;
using LightwardenLite.Game;
using LightwardenLite.Windows;

namespace LightwardenLite;

/// <summary>
/// Lightwarden Lite —— 0.6.x：推翻重来，按原版 Lightwarden 的插件源码（AGPL v3）重写。
///
/// 0.3/0.4 是在 Present 后面拿深度和颜色重画整幅画面（假太阳、假阴影、假云、假反射）。
/// 那条路的死结：原版根本不是这么干的 —— 它的渲染在 ReShade 插件端，Dalamud 插件只负责
/// **读写游戏自己的状态**。趴在画面上重算，参数稍偏就是全屏发灰 / 波纹 / 像套了层膜。
///
/// 0.5 只写游戏状态，但两个功能都是自己重新发明轮子：IK 骨链找错 + 写回方式不对；
/// 光照则是每帧乘一个偏移量，跟游戏打架。所以「全都没生效」。
///
/// 0.6 的取舍：只保留**原版插件源码里能直接对着抄**的两件事，其余一律不做 ——
///
///   ① 真实太阳方向（Game/TrueSun.cs）：钩环境交接，把光方向改写成指向天上的太阳。
///      → 影子终于从太阳那边投出来，斜阳下有长影子。
///   ② 足部 IK（Character/FootIk.cs + LegIk.cs + FootPlan.cs）：anim.update 钩子里两骨解算。
///      → 脚踩在台阶、斜坡、楼梯上。
///
/// 体积云 / 环境光遮蔽 / 护甲反射 / 皮肤透光：这些在 ReShade 插件端（未开源），
/// 而且正是把 4090 跑成 30 fps 的部分 —— 4060 Laptop 上本来也不该开。不做，也不假装做了。
/// </summary>
public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PluginInterface { get; private set; } = null!;
    [PluginService] internal static ICommandManager CommandManager { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IClientState ClientState { get; private set; } = null!;
    [PluginService] internal static IChatGui ChatGui { get; private set; } = null!;
    [PluginService] internal static IObjectTable ObjectTable { get; private set; } = null!;
    [PluginService] internal static ICondition Conditions { get; private set; } = null!;
    [PluginService] internal static IGameInteropProvider GameInterop { get; private set; } = null!;
    [PluginService] internal static ISigScanner SigScanner { get; private set; } = null!;
    [PluginService] internal static IGameGui GameGui { get; private set; } = null!;

    public const string CommandName = "/lwlite";

    public Configuration Config { get; }
    public string Name => "Lightwarden Lite";
    public static string VersionText { get; private set; } = "0.0.0.0";

    internal readonly FootIk Feet = new();
    internal readonly StepSmoother Steps = new();
    internal readonly TrueSun Sun = new();
    internal readonly ShadowMaps Shadows = new();
    internal readonly AtmosClouds Clouds = new();
    /// <summary>盔甲金属反射 + 角色补光（add-on 的 Gear / CamLight 两个小区）。</summary>
    internal readonly AtmosGear Gear = new();

    /// <summary>最近一次「反射管线总开关」的写入结果（大结构 Local\FFXIVDofBridge.v1 +256）。</summary>
    internal Game.ShadowBridge.BitWrite ReflLast;

    // 角色部分的三个开关（同一块大结构，各自只翻一位）。写入结果留在 HUD/设置窗口直接看。
    internal Game.ShadowBridge.BitWrite SkinLast, TransLast, HairLast, CapsuleLast;

    /// <summary>水面：反射开关的写入结果 + 三个数值的写入结果（没接管时是空结果）。</summary>
    internal Game.ShadowBridge.BitWrite WaterLast;
    internal Game.ShadowBridge.ValueWrite WaterValsLast;

    public readonly WindowSystem WindowSystem = new("LightwardenLite");
    private readonly MainWindow mainWindow;
    private readonly HudWindow hudWindow;

    public Plugin()
    {
        VersionText = typeof(Plugin).Assembly.GetName().Version?.ToString() ?? "?";
        Diag.Write("构造开始");

        try
        {
            Config = PluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[LWLite] 读取配置失败，使用默认值");
            Config = new Configuration();
        }
        Migrate();

        try
        {
            mainWindow = new MainWindow(this);
            hudWindow = new HudWindow(this);
            WindowSystem.AddWindow(mainWindow);
            WindowSystem.AddWindow(hudWindow);
            PluginInterface.UiBuilder.Draw += DrawUi;
            PluginInterface.UiBuilder.OpenConfigUi += OpenConfig;
            PluginInterface.UiBuilder.OpenMainUi += OpenConfig;
        }
        catch (Exception ex)
        {
            Log.Error(ex, "[LWLite] 界面初始化失败");
            mainWindow = null!;
            hudWindow = null!;
        }

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Lightwarden Lite：/lwlite status | sun on/off | shadow on/off | steps | ik | ik scan on/off | ik sig | ik addr <rva> | ik test | ik lift <cm> | ik low on/off | ik lowshare <0~1> | ik lowreach <秒> | report | ui",
        });

        // 让 IK 能脱离每帧循环单独装钩子（强制测试要用）
        try { Feet.Attach(GameInterop, SigScanner); } catch (Exception ex) { Log.Error(ex, "[LWLite] 挂接游戏服务失败"); }
        // SetDrawOffset 最终写偏移时向 IK 取本地视觉下压（只影响显示，不改 Position）
        Steps.ExtraDrop = Feet.VisualDropOf;

        Framework.Update += OnTick;

        Diag.Write("构造完成");
        Log.Information($"[LWLite] 已加载 v{VersionText}（真实太阳方向 + 足部IK；不接管任何像素）");
    }

    private void Migrate()
    {
        // v5：v4 及更早的默认值是"全关"、而且 IK 骨名指向不存在的 asi_c —— 一律回到 v5 默认。
        if (Config.Version < 5)
        {
            Config.Version = 5;
            Config.EnableTrueSun = true;
            Config.EnableFootIk = true;
            Config.SunMinElevation = 15f;
            Config.SunAmount = 1f;
            Log.Information("[LWLite] 配置已迁移到 v5：真实太阳 + 足部IK 默认开启");
        }

        // v6：体积云第一次真正跑起来。0.8.7 的默认值（密度 1.7 / 48 步）实测会闪 ——
        // 密度大 + 步数少 = 采样不足，云表面就会抖。先降到 1.1 与 64 步。
        // 想恢复原样：/lwlite clouds density 1.7 再 /lwlite clouds steps 48。
        if (Config.Version < 6)
        {
            Config.Version = 6;
            Config.CloudDensity = 1.1f;
            Config.CloudSteps = 64;
            Config.CloudEvery = true;
            Log.Information("[LWLite] 配置已迁移到 v6：云默认 密度 1.1 / 64 步 / 每帧全分辨率");
        }

        // v7：形状表。0.8.7/0.8.8 写的是「形状表关掉时」的兜底值（云底 986 / 厚 1701 / 速度 20），
        // 那是原版最难看的一层板 —— 云丑就是这个原因。v7 起打开形状表，逐天气查七项。
        // 同时把密度改回**倍率**（乘在逐天气密度上），步数回到预设 63。
        if (Config.Version < 7)
        {
            Config.Version = 7;
            Config.CloudTypes = true;
            Config.CloudDensity = 1.7f;
            Config.CloudSteps = 63;
            Config.CloudFadeKm = 59f;
            Config.CloudRagged = 0.59f;
            Config.CloudTowersHeight = 1f;
            Config.CloudTowersFar = 0.24f;
            Config.CloudCirrus = true;
            Config.CloudCirrusAmount = 0.38f;
            Config.CloudCirrusHeight = 15000f;
            Config.CloudBanks = true;
            Config.CloudBanksAmount = 0.6f;
            Log.Information("[LWLite] 配置已迁移到 v7：体积云改用逐天气形状表（密度 1.7 倍率 / 63 步）");
        }

        // v8：盔甲金属反射 + 角色补光（add-on 的 Gear / CamLight 两个独立小区）。
        // 这两块之前完全没写，所以老配置里没有这些字段 —— 一次性写成原版出货预设。
        if (Config.Version < 8)
        {
            Config.Version = 8;
            Config.EnableGear = true;
            Config.GearPolish = 0.8f;
            Config.GearShine = 1.28f;
            Config.HairPolish = 0.76f;
            Config.OlderMetalLikeNewer = true;
            Config.EnableCamLight = true;
            Config.CamLight = 0.53f;
            Config.CamLightNight = 0.21f;
            Config.CamLightEyes = true;
            Config.CamLightEyesStrength = 1f;
            Config.GearRimFollow = true;
            Config.GearRim = 1f;
            Log.Information("[LWLite] 配置已迁移到 v8：盔甲反射 抛光 0.8 / 反射 x1.28 / 头发 0.76；角色补光 0.53（夜 0.21）");
        }

        // v9：反射管线总开关（大结构里的 ReflEnabled）。0.8.11 只写了 Gear/CamLight 两个小区，
        // 回执里「这一帧画了几个装备」永远是 0 —— 因为反射通道根本没开。
        // 这一位在 2976 字节的大结构里，我们只翻它、不重构别的字段（§3.1k）。
        if (Config.Version < 9)
        {
            Config.Version = 9;
            Config.GearReflection = true;
            Log.Information("[LWLite] 配置已迁移到 v9：打开反射管线总开关 refl（之前装备反射参数写对了但通道没开）");
        }

        // v10：角色部分（同一块大结构，各自只翻一位）。默认全关 —— 每一项都会真的改画面。
        if (Config.Version < 10)
        {
            Config.Version = 10;
            Config.SkinSubsurface = false;
            Config.SkinTransmission = false;
            Config.HairTransmission = false;
            Config.CapsuleShadows = false;
            Log.Information("[LWLite] 配置已迁移到 v10：新增角色部分四个开关（皮肤次表面 / 皮肤透光 / 头发透光 / 胶囊阴影），默认全关");
        }

        // v11：水面反射（大结构 ReflWater）+ 三个数值的"接管"开关。
        // 反射默认开（这一位是让 add-on 接手水面反射的关键）；数值默认不接管 —— 那是原版的地盘。
        if (Config.Version < 11)
        {
            Config.Version = 11;
            Config.WaterReflection = true;
            Config.TakeWaterValues = false;
            Config.WaterRough = 0.05f;
            Config.WaterSharp = 30f;
            Config.WaterRipple = 4f;
            Log.Information("[LWLite] 配置已迁移到 v11：打开水面反射；水面数值仍由原版提供（可用「接管水面数值」改为自己写）");
        }

        if (Config.Version != saveMark) { Save(); saveMark = Config.Version; }
    }

    // ── 每帧 ──────────────────────────────────────────────────────────────────

    private void OnTick(IFramework framework)
    {
        // 三个模块各自 try：任何一个是坏的时候，不能让另外两个跟着一帧不跑。
        // （上一版共用一个 try，太阳那边只要抛一次，IK 就整个静默了 —— 表现和"没实现"一模一样。）
        var dt = 1f / 60f;
        try { dt = (float)framework.UpdateDelta.TotalSeconds; } catch { }
        if (!(dt > 0f) || float.IsNaN(dt)) dt = 1f / 60f;

        var loggedIn = false;
        var busy = true;
        var aloft = false;
        try
        {
            loggedIn = ClientState.IsLoggedIn && ObjectTable.LocalPlayer != null;
            var betweenAreas = Conditions[ConditionFlag.BetweenAreas] || Conditions[ConditionFlag.BetweenAreas51];
            busy = !loggedIn || betweenAreas;
            aloft = Conditions[ConditionFlag.InFlight] || Conditions[ConditionFlag.Diving] || Conditions[ConditionFlag.Swimming];
        }
        catch (Exception ex) { LogOnce("state", ex, "[LWLite] 读游戏状态失败"); }

        try
        {
            Sun.MinElevationDegrees = Config.SunMinElevation;
            Sun.Amount = Config.SunAmount;
            Sun.SmoothSeconds = Config.SunSmoothSeconds;
            Sun.LiftAmount = Config.EnableOvercastLift ? Math.Clamp(Config.OvercastLiftAmount, 0f, 1f) : 0f;
            Sun.LeastFromUp = Math.Clamp(Config.OvercastLeastFromUp, 0f, 60f);
            Sun.DuskStrength = Math.Clamp(Config.DuskLiftStrength, 0f, 1f);
            Sun.DuskBand = Math.Clamp(Config.DuskLiftBand, 1f, 60f);
            Sun.Tick(GameInterop, SigScanner, Config.EnableTrueSun && !busy);
        }
        catch (Exception ex) { LogOnce("sun", ex, "[LWLite] 太阳模块异常"); }

        try
        {
            Shadows.Tick(GameInterop, SigScanner, Config.EnableShadowRes && loggedIn, Config.ShadowSunWidth);
        }
        catch (Exception ex) { LogOnce("shadow", ex, "[LWLite] 阴影图模块异常"); }

        try
        {
            // 体积云：往 add-on 的共享内存喂参数（不接管像素，渲染在 add-on 里）
            Clouds.On = Config.EnableClouds;
            Clouds.HideGame = Config.CloudHideGame;
            Clouds.Types = Config.CloudTypes;
            Clouds.DensityMul = Config.CloudDensity;
            Clouds.Steps = Config.CloudSteps;
            Clouds.Sun = Config.CloudSun;
            Clouds.Sky = Config.CloudSky;
            Clouds.FadeM = Math.Clamp(Config.CloudFadeKm, 1f, 200f) * 1000f;
            Clouds.CoverOffset = Config.CloudCoverOffset;
            Clouds.Ragged = Config.CloudRagged;
            Clouds.TowersHeight = Config.CloudTowersHeight;
            Clouds.TowersFar = Config.CloudTowersFar;
            Clouds.Cirrus = Config.CloudCirrus;
            Clouds.CirrusAmount = Config.CloudCirrusAmount;
            Clouds.CirrusHeight = Config.CloudCirrusHeight;
            Clouds.Banks = Config.CloudBanks;
            Clouds.BanksAmount = Config.CloudBanksAmount;
            Clouds.Shadows = Config.CloudShadows;
            Clouds.SafeMode = Config.CloudSafeMode;
            Clouds.Every = Config.CloudEvery;
            Clouds.Weather = Sun.Weather;
            // add-on 的月光/云影要用天体方向；区域 id 决定「天区塔状云」发不发
            Clouds.SkySunY = float.IsFinite(Sun.SkyElevation)
                ? MathF.Sin(Sun.SkyElevation * (MathF.PI / 180f))
                : float.NaN;
            try { Clouds.Zone = (int)ClientState.TerritoryType; } catch { }
            Clouds.Tick(dt);
        }
        catch (Exception ex) { LogOnce("clouds", ex, "[LWLite] 体积云模块异常"); }

        try
        {
            // 盔甲金属反射 + 角色补光：同一条共享内存里的两个独立小区（Gear 280 / CamLight 304）
            var g = Gear;
            g.On = Config.EnableGear;
            g.Polish = Config.GearPolish;
            g.Shine = Config.GearShine;
            g.Hair = Config.HairPolish;
            g.MetalView = Config.GearMetalView;
            g.OlderMetal = Config.OlderMetalLikeNewer;
            g.OlderSun = Config.OlderMetalSun;
            g.OlderBare = Config.OlderMetalBare;
            g.OlderBareAmount = Config.OlderMetalBareAmount;
            g.OlderSharp = Config.OlderMetalSharp;
            g.OlderLamps = Config.OlderMetalLamps;
            g.OlderCamera = Config.OlderMetalCamera;
            g.CamOn = Config.EnableCamLight;
            g.CamLight = Config.CamLight;
            g.CamLightNight = Config.CamLightNight;
            g.Eyes = Config.CamLightEyes;
            g.EyesStrength = Config.CamLightEyesStrength;
            g.RimFollow = Config.GearRimFollow;
            g.Rim = Config.GearRim;
            // 夜的程度：太阳方向 Y 越低越夜（和云的月光权重用同一条曲线）
            var skyY = float.IsFinite(Sun.SkyElevation)
                ? MathF.Sin(Sun.SkyElevation * (MathF.PI / 180f))
                : float.NaN;
            g.Night = AtmosClouds.NightWeight(skyY);
            g.Tick();

            // 反射管线总开关（大结构里的 ReflEnabled）：原版插件先整块发布，我们只翻这一位。
            // 关掉时写 0 —— 那正好也是原版关着时写进去的值，所以不会跟它打架。
            ReflLast = Game.ShadowBridge.SetRefl(Config.EnableGear && Config.GearReflection);

            // 角色部分（同一块大结构，各自只翻一位）
            SkinLast    = Game.ShadowBridge.SetSkin(Config.SkinSubsurface);
            TransLast   = Game.ShadowBridge.SetSkinTrans(Config.SkinTransmission);
            HairLast    = Game.ShadowBridge.SetHairTrans(Config.HairTransmission);
            CapsuleLast = Game.ShadowBridge.SetCapsules(Config.CapsuleShadows);

            // 水面：开关一位；三个数值只在「接管」打开时才写
            WaterLast = Game.ShadowBridge.SetWaterRefl(Config.WaterReflection);
            WaterValsLast = Config.TakeWaterValues
                ? Game.ShadowBridge.SetWaterValues(Config.WaterRough, Config.WaterSharp, Config.WaterRipple)
                : new Game.ShadowBridge.ValueWrite { Ok = true, Idle = true, Why = "" };
        }
        catch (Exception ex) { LogOnce("gear", ex, "[LWLite] 盔甲/角色补光模块异常"); }

        try
        {
            // 必须早于 Feet.Frame：IK 要读这一帧的台阶平滑量，并把下压量写回去
            Steps.Frame(GameInterop,
                        (Config.EnableStepSmooth || Config.EnableFootIk) && !busy,
                        Config.EnableStepSmooth && !busy,
                        Config.FootIkOthers && !busy,
                        Config.FootIkOthers && !busy,
                        Config.StepSettle, Config.StepLargest, dt, aloft);
        }
        catch (Exception ex) { LogOnce("steps", ex, "[LWLite] 台阶平滑模块异常"); }

        try
        {
            Feet.RollStrength = Config.FootIkRoll ? 1f : 0f;
            Feet.SoftKnee = Config.FootIkSoftKnee;
            Feet.DebugBoost = Math.Clamp(Config.FootIkDebugBoost, 1f, 6f);
            Feet.Response = Math.Clamp(Config.FootIkResponse, 0.25f, 4f);
            Feet.RayFilter = Config.FootIkRayFilter;
            Feet.RootSeen = Config.FootIkRootSeen;
            Feet.LowGround = Config.FootIkLowGround;
            Feet.LowWalkShare = Config.FootIkLowWalkShare;
            Feet.LowReachTime = Config.FootIkLowReachTime;
            Feet.ExactMesh = Config.FootIkExactMesh;
            Feet.Frame(GameInterop, SigScanner,
                       Config.EnableFootIk && !busy && !ClientState.IsGPosing,
                       Config.FootIkOthers && !busy,
                       Config.FootIkSkirt,
                       dt, aloft,
                       Config.FootIkEmotes,
                       Config.FootIkWalk,
                       Steps);
            Feet.TickScan(Config.FootIkScanPreview && loggedIn && !busy && !ClientState.IsGPosing);
        }
        catch (Exception ex) { LogOnce("feet", ex, "[LWLite] 足部IK模块异常"); }
    }

    private void DrawUi()
    {
        WindowSystem.Draw();
        if (!Config.FootIkScanPreview) return;
        try { Feet.DrawScan(GameGui); }
        catch (Exception ex) { LogOnce("ikscan", ex, "[LWLite] IK 扫描预览绘制失败"); }
    }

    private readonly HashSet<string> loggedOnce = new();
    private int saveMark = -1;

    /// <summary>同一个模块的异常只记一次日志，免得每帧刷爆 dalamud.log。</summary>
    private void LogOnce(string key, Exception ex, string what)
    {
        if (!loggedOnce.Add(key)) return;
        Log.Error(ex, what + "（每个模块只记一次）");
    }

    // ── 命令 ──────────────────────────────────────────────────────────────────

    private void OnCommand(string command, string args)
    {
        var raw = (args ?? string.Empty).Trim();
        var a = raw.ToLowerInvariant();

        // /lwlite ik lift <厘米>：带数字的参数，先在这儿拦下来，免得在 switch 里塞一堆 default
        if (a.StartsWith("ik lift ", StringComparison.Ordinal))
        {
            var txt = raw[8..].Trim();
            if (txt.EndsWith("cm", StringComparison.OrdinalIgnoreCase)) txt = txt[..^2].Trim();
            if (float.TryParse(txt, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var cm)
                && cm >= 0f && cm <= 40f)
            {
                Feet.DebugLift = cm / 100f;
                Print(cm <= 0f
                    ? "模拟抬高：关（左脚地面回到真实值）"
                    : $"模拟抬高：把左脚底下的地面抬高 {cm:0.#} cm —— 只改了这一条输入，后面全照常跑。看左脚有没有抬起来；/lwlite ik lift 0 关掉。");
            }
            else Print("用法：/lwlite ik lift <0~40，单位厘米>");
            return;
        }

        // /lwlite ik lowshare <0~1>：低点判定（实验）里走路时身体下沉比例，现场调、写进配置
        if (a.StartsWith("ik lowshare ", StringComparison.Ordinal))
        {
            var txt = raw[12..].Trim();
            if (float.TryParse(txt, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var sh))
            {
                Config.FootIkLowWalkShare = Math.Clamp(sh, 0f, 1f);
                Save();
                Print($"低点判定·走路下沉比例 = {Config.FootIkLowWalkShare:0.##}（0~1，相对 MaxDrop；旧行为固定 0.4）");
            }
            else Print("用法：/lwlite ik lowshare <0~1>");
            return;
        }

        // /lwlite ik lowreach <秒>：悬空脚被吸到下方地面的时间常数（现场调、写进配置）
        if (a.StartsWith("ik lowreach ", StringComparison.Ordinal))
        {
            var txt = raw[12..].Trim();
            if (txt.EndsWith("s", StringComparison.OrdinalIgnoreCase)) txt = txt[..^1].Trim();
            if (float.TryParse(txt, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var sec))
            {
                Config.FootIkLowReachTime = Math.Clamp(sec, 0.05f, 1.5f);
                Save();
                Print($"低点判定·悬空脚吸脚时间 = {Config.FootIkLowReachTime:0.##} s（越大越慢越柔；只在低点判定开着时有效）");
            }
            else Print("用法：/lwlite ik lowreach <0.05~1.5，单位秒>");
            return;
        }

        // /lwlite clouds <键> <值>：现场调云参数（立刻生效、写进配置）。只用来试参数，不用重新编译。
        //
        // 只有「三个词」才在这里接管。`clouds on` / `clouds off` / `clouds preset light` 是单词命令，
        // 必须落到后面的 switch —— 0.8.8~0.8.10 这里无条件 return，把 `clouds on|off` 整个吃掉了。
        if (a.StartsWith("clouds ", StringComparison.Ordinal))
        {
            var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
            {
                var key = parts[1].ToLowerInvariant();
                var okNum = float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                                           System.Globalization.CultureInfo.InvariantCulture, out var v);
                switch (key)
                {
                    case "density" when okNum:
                        Config.CloudDensity = Math.Clamp(v, 0.25f, 4f);
                        Print($"云密度倍率 = {Config.CloudDensity:0.##}（0.25~4，乘在逐天气密度上；太大就厚成一堵墙）");
                        break;
                    case "steps" when okNum:
                        Config.CloudSteps = (int)Math.Clamp(MathF.Round(v), 16f, 128f);
                        Print($"云步进 = {Config.CloudSteps}（16~128，越多越实、越吃显卡）");
                        break;
                    case "sun" when okNum:
                        Config.CloudSun = Math.Clamp(v, 0f, 4f);
                        Print($"云的阳光强度 = {Config.CloudSun:0.##}");
                        break;
                    case "sky" when okNum:
                        Config.CloudSky = Math.Clamp(v, 0f, 4f);
                        Print($"云的环境光强度 = {Config.CloudSky:0.##}");
                        break;
                    case "cover" when okNum:
                        Config.CloudCoverOffset = Math.Clamp(v, -1f, 1f);
                        Print($"云量偏移 = {Config.CloudCoverOffset:0.##}（在天气云量上加减）");
                        break;
                    case "fade" when okNum:
                        Config.CloudFadeKm = Math.Clamp(v, 1f, 200f);
                        Print($"云淡出距离 = {Config.CloudFadeKm:0} km（预设 59）");
                        break;
                    case "ragged" when okNum:
                        Config.CloudRagged = Math.Clamp(v, 0f, 2f);
                        Print($"破碎度倍率 = {Config.CloudRagged:0.##}（0 边缘光滑 / 1 表定值 / 2 两倍破碎；预设 0.59）");
                        break;
                    case "towers" when okNum:
                        Config.CloudTowersHeight = Math.Clamp(v, 0.5f, 2f);
                        Print($"塔状云高度倍率 = {Config.CloudTowersHeight:0.##}（只影响雷雨/积云这类长得高的天气）");
                        break;
                    case "far" when okNum:
                        Config.CloudTowersFar = Math.Clamp(v, 0f, 2f);
                        Print($"地平线塔状云倍率 = {Config.CloudTowersFar:0.##}（预设 0.24）");
                        break;
                    case "cirrus" when okNum:
                        Config.CloudCirrusAmount = Math.Clamp(v, 0f, 2f);
                        Print($"卷云量倍率 = {Config.CloudCirrusAmount:0.##}（预设 0.38）");
                        break;
                    case "banks" when okNum:
                        Config.CloudBanksAmount = Math.Clamp(v, 0f, 1f);
                        Print($"云堤强度 = {Config.CloudBanksAmount:0.##}（0 = 处处一样厚 / 1 = 深堆 + 大片空隙；预设 0.6）");
                        break;
                    case "preset":
                        var want = parts[2].ToLowerInvariant();
                        if (want is "light" or "0" or "轻量") ApplyCloudPreset(0);
                        else if (want is "high" or "2" or "高清") ApplyCloudPreset(2);
                        else if (want is "standard" or "std" or "1" or "标准") ApplyCloudPreset(1);
                        else { Print("用法：/lwlite clouds preset light|standard|high"); return; }
                        return;   // ApplyCloudPreset 自己 Save + Print
                    case "types":
                        Config.CloudTypes = parts[2] is "on" or "1" or "true";
                        Print($"逐天气形状表 = {(Config.CloudTypes ? "开（云底/厚度/云型/破碎度/风速按天气查表）" : "关（退回 986 m 一层板 —— 难看，只用来对照）")}");
                        break;
                    case "every":
                        Config.CloudEvery = parts[2] is "on" or "1" or "true";
                        Print($"每帧全分辨率 = {(Config.CloudEvery ? "开（更稳、更吃显卡）" : "关（按帧轮换更新，可能看得见抖）")}");
                        break;
                    default:
                        Print("用法：/lwlite clouds preset light|standard|high | density 1.7 | steps 63 | sun 1.4 | sky 1.2 | cover 0.1 | fade 59 | ragged 0.59 | towers 1.0 | far 0.24 | cirrus 0.38 | banks 0.6 | types on|off | every on|off");
                        return;
                }
                Save();
                return;
            }
            // 不是「键 值」形式（比如 clouds on|off）→ 不接管，落到后面的 switch
        }

        // /lwlite gear <键> <值>：现场调盔甲反射 / 角色补光，立刻生效 + 存盘
        if (a.StartsWith("gear ", StringComparison.Ordinal))
        {
            var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
            {
                var key = parts[1].ToLowerInvariant();
                var okNum = float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                                           System.Globalization.CultureInfo.InvariantCulture, out var v);
                switch (key)
                {
                    case "polish" when okNum:
                        Config.GearPolish = Math.Clamp(v, 0f, 1f);
                        Print($"装备抛光 = {Config.GearPolish:0.00}（0 = 游戏自己的材质，预设 0.8）");
                        break;
                    case "shine" when okNum:
                        Config.GearShine = Math.Clamp(v, 1f, 4f);
                        Print($"装备反射亮度 = x{Config.GearShine:0.00}（1 = 不加强，预设 1.28）");
                        break;
                    case "hair" when okNum:
                        Config.HairPolish = Math.Clamp(v, 0f, 1f);
                        Print($"头发抛光 = {Config.HairPolish:0.00}（预设 0.76）");
                        break;
                    case "cam" when okNum:
                        Config.CamLight = Math.Clamp(v, 0f, 2f);
                        Print($"角色补光（白天）= x{Config.CamLight:0.00}（1 = 游戏自己的值，预设 0.53）");
                        break;
                    case "camnight" when okNum:
                        Config.CamLightNight = Math.Clamp(v, 0f, 2f);
                        Print($"角色补光（夜里）= x{Config.CamLightNight:0.00}（预设 0.21）");
                        break;
                    case "rim" when okNum:
                        Config.GearRim = Math.Clamp(v, 0f, 2f);
                        Print($"装备轮廓光 = x{Config.GearRim:0.00}（预设 1）");
                        break;
                    case "eyes":
                        Config.CamLightEyes = parts[2] is "on" or "1" or "true";
                        Print($"眼睛高光跟随补光 = {(Config.CamLightEyes ? "开" : "关")}");
                        break;
                    case "older" when okNum:
                        Config.OlderMetalLikeNewer = v > 0f;
                        Print($"老装备金属按新装备算 = {(Config.OlderMetalLikeNewer ? "开" : "关")}");
                        break;
                    case "view":
                        Config.GearMetalView = parts[2] is "on" or "1" or "true";
                        Print($"金属调试视图 = {(Config.GearMetalView ? "开（旧材质金属量染成品红，只用来对照）" : "关")}");
                        break;
                    case "refl":
                        Config.GearReflection = parts[2] is "on" or "1" or "true";
                        Print($"反射管线 refl = {(Config.GearReflection ? "开（add-on 的反射通道开始工作）" : "关（写 0 = 原版关着时的值）")}");
                        Print("  这一位在另一块 2976 字节的大结构里；写入结果看 /lwlite gear 的 refl 行。");
                        break;
                    default:
                        Print("用法：/lwlite gear polish 0.8 | shine 1.3 | hair 0.76 | cam 0.53 | camnight 0.21 | rim 1.0 | eyes on|off | older 1|0 | view on|off | refl on|off");
                        return;
                }
                Save();
                return;
            }
            // 不是「键 值」形式（比如 gear on|off）→ 不接管，落到后面的 switch
        }

        // /lwlite ik addr <十六进制 RVA>：手动指定钩子地址，拆旧装新
        if (a.StartsWith("ik addr ", StringComparison.Ordinal))
        {
            var txt = raw[8..].Trim();
            if (txt.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) txt = txt[2..];
            if (long.TryParse(txt, System.Globalization.NumberStyles.HexNumber,
                              System.Globalization.CultureInfo.InvariantCulture, out var rva) && rva >= 0)
                Print(Feet.Retry(rva));
            else Print("用法：/lwlite ik addr 0xD486A（十六进制 RVA，0 表示回到自动定位）");
            return;
        }

        // /lwlite water <键> <值>：水面反射开关与三个数值
        if (a.StartsWith("water ", StringComparison.Ordinal))
        {
            var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
            {
                var key = parts[1].ToLowerInvariant();
                var on = parts[2] is "on" or "1" or "true";
                var okNum = float.TryParse(parts[2], System.Globalization.NumberStyles.Float,
                                           System.Globalization.CultureInfo.InvariantCulture, out var v);
                switch (key)
                {
                    case "refl":
                        Config.WaterReflection = on;
                        Print($"水面反射 = {(on ? "开" : "关")}");
                        break;
                    case "take":
                        Config.TakeWaterValues = on;
                        Print($"接管水面数值 = {(on ? "开（从此我们写粗糙/清晰/波纹）" : "关（交回原版的值）")}");
                        break;
                    case "rough" when okNum:
                        Config.TakeWaterValues = true;
                        Config.WaterRough = Math.Clamp(v, 0f, 1f);
                        Print($"水面粗糙度 = {Config.WaterRough:0.000}（0 = 镜面；已自动打开「接管」）");
                        break;
                    case "sharp" when okNum:
                        Config.TakeWaterValues = true;
                        Config.WaterSharp = Math.Clamp(v, 1f, 2000f);
                        Print($"水面清晰度 = {Config.WaterSharp:0}（越大越锐；已自动打开「接管」）");
                        break;
                    case "ripple" when okNum:
                        Config.TakeWaterValues = true;
                        Config.WaterRipple = Math.Clamp(v, 0f, 32f);
                        Print($"水面波纹 = {Config.WaterRipple:0.0}（已自动打开「接管」）");
                        break;
                    default:
                        Print("用法：/lwlite water refl|take on|off｜rough 0.05｜sharp 30｜ripple 4");
                        return;
                }
                Save();
                return;
            }
        }

        // /lwlite char <键> <值>：角色部分的四个开关（同一块大结构的四个位）
        if (a.StartsWith("char ", StringComparison.Ordinal))
        {
            var parts = raw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 3)
            {
                var key = parts[1].ToLowerInvariant();
                var on = parts[2] is "on" or "1" or "true";
                switch (key)
                {
                    case "skin":    Config.SkinSubsurface = on;  Print($"皮肤次表面散射 = {(on ? "开" : "关")}"); break;
                    case "trans":   Config.SkinTransmission = on; Print($"皮肤透光 = {(on ? "开" : "关")}"); break;
                    case "hair":    Config.HairTransmission = on; Print($"头发透光 = {(on ? "开" : "关")}"); break;
                    case "capsule": Config.CapsuleShadows = on;   Print($"角色胶囊阴影 = {(on ? "开" : "关")}"); break;
                    default:
                        Print("用法：/lwlite char skin|trans|hair|capsule on|off");
                        return;
                }
                Save();
                Print("  写入结果看 /lwlite char（下一帧就会报）。");
                return;
            }
            // 不是「键 值」形式 → 落到 switch
        }

        switch (a)
        {
            case "":
            case "help":
                OpenConfig();
                Print("status | sun on|off | shadow on|off | clouds | clouds on|off | clouds preset light|standard|high | gear | gear on|off | camlight on|off | char | char <键> on|off | water | water <键> <值> | dof | dof dump | steps | ik | ik sig | sig | ik addr <rva> | ik test | ik lift <cm> | ik low on|off | ik lowshare <0~1> | ik lowreach <秒> | ik on|off | report | hud | ui");
                break;

            case "status":
                Print(StatusLine());
                Print("太阳：" + Sun.Status);
                Print("阴影图：" + Shadows.Status);
                Print("台阶平滑：" + Steps.Status);
                Print("体积云：" + Clouds.Status);
                Print($"IK：{Feet.Status}｜角色 {Feet.Characters}｜本帧修正 {Feet.Adjusting}｜钩子调用 {Feet.GetHookCalls()}");
                break;

            case "sun on":
                Config.EnableTrueSun = true; Save();
                Print("真实太阳方向：开");
                break;

            case "sun off":
                Config.EnableTrueSun = false; Save();
                Print("真实太阳方向：关（游戏自己的打光角度）");
                break;

            case "light":
                Print(Game.TrueSun.DumpLightBlock());
                break;

            case "atmos":
            case "addon":
                Print(Game.AtmosProbe.Probe());
                break;

            case "ik on":
                Config.EnableFootIk = true; Save();
                Print("足部 IK：开");
                break;

            case "steps on":
                Config.EnableStepSmooth = true; Save();
                Print("台阶平滑：开");
                break;

            case "steps off":
                Config.EnableStepSmooth = false; Save();
                Steps.ReleaseAll();
                Print("台阶平滑：关（偏移已还给游戏）");
                break;

            case "steps":
                Print(Steps.Status);
                break;

            case "sig":
                Print("── 太阳 / 阴影图 定位诊断 ──");
                foreach (var line in TrueSun.SigReport().Split('\n')) Print("[太阳] " + line);
                foreach (var line in ShadowMaps.SigReport().Split('\n')) Print("[阴影] " + line);
                break;

            case "ik sig":
                Print("── IK 定位诊断 ──");
                foreach (var line in FootIk.SigReport().Split('\n')) Print(line);
                break;

            case "ik":
            case "ik status":
                Print(Feet.Funnel());
                Print(Feet.Live());
                Print($"钩子={Feet.Status}｜角色 {Feet.Characters}｜可接管见漏斗｜保持 {Feet.KeptOk}/{Feet.KeptOf}");
                Print($"低点判定（实验）={(Config.FootIkLowGround ? "开" : "关")}｜走路下沉比例 {Config.FootIkLowWalkShare:0.##}｜悬空脚吸脚时间 {Config.FootIkLowReachTime:0.##} s");
                Print($"精确碰撞网格={(Config.FootIkExactMesh ? "开" : "关（回退射线）")}（/lwlite ik exact on|off）｜实时扫描预览={(Config.FootIkScanPreview ? "开" : "关")}（/lwlite ik scan on|off）");
                break;

            case "ik exact":
                Print($"精确碰撞网格：{(Config.FootIkExactMesh ? "开" : "关（回退射线）")}｜上一帧 {(Feet.LastMeshValid ? $"有效 {Feet.LastMeshTris} 三角 / {Feet.LastMeshMs:0.00} ms" : "无效（回退射线）")}｜精确脚 左{(Feet.LastExactFootL ? "精确" : "射线")} 右{(Feet.LastExactFootR ? "精确" : "射线")}");
                break;

            case "ik exact on":
                Config.FootIkExactMesh = true; Save();
                Print("精确碰撞网格：开 —— 直接读游戏 BGCollision 真实地面三角形，脚底 4×3 足迹拟合支撑平面（每 5 帧/移动 0.30 m 刷新）。");
                break;

            case "ik exact off":
                Config.FootIkExactMesh = false; Save();
                Print("精确碰撞网格：关 —— 回退到原来的单点竖直射线。");
                break;

            case "ik scan on":
                Config.FootIkScanPreview = true; Save();
                Print("IK 实时扫描预览：开（真实碰撞三角形 + 脚底 12 点足迹 + 根/脚跟/脚尖射线；每 100 ms 更新）");
                break;

            case "ik scan off":
                Config.FootIkScanPreview = false; Save();
                Print("IK 实时扫描预览：关");
                break;

            case "ik scan":
                Print($"IK 实时扫描预览：{(Config.FootIkScanPreview ? "开" : "关")}");
                break;

            case "ik low":
                Print($"低点判定（实验）：{(Config.FootIkLowGround ? "开" : "关")}｜走路下沉比例 {Config.FootIkLowWalkShare:0.##}（相对 MaxDrop；旧行为 0.4）｜悬空脚吸脚时间 {Config.FootIkLowReachTime:0.##} s");
                break;

            case "ik low on":
                Config.FootIkLowGround = true; Save();
                Print("低点判定（实验）：开 —— 脚底地面低于根平面时也按低点落脚；悬空脚会伸腿吸到下方平台；身体可被低点压低。");
                break;

            case "ik low off":
                Config.FootIkLowGround = false; Save();
                Print("低点判定（实验）：关 —— 回到 0.8.16.0 的行为（只认高点；须有一脚仍在根平面附近才沉）。");
                break;

            case "ik test":
                {
                    var p = ObjectTable.LocalPlayer;
                    Print(p == null ? "先登入" : Feet.ForceTestAt(p.Address));
                }
                break;

            case "ik lift":
            case "ik lift 0":
                Feet.DebugLift = 0f;
                Print("模拟抬高：关（左脚地面回到真实值）");
                break;

            case "ik off":
                Config.EnableFootIk = false; Save();
                Feet.Release();
                Print("足部 IK：关（脚回到动画自己的位置）");
                break;

            case "clouds":
                Print($"体积云：{Clouds.Status}");
                Print($"  发布 {Clouds.Publishes} 次｜add-on 版本 {Clouds.AddonMinor}｜回执 状态 0x{Clouds.AddonStatus:X8} 序号 {Clouds.AddonSeq}｜{(Clouds.Rendering ? "add-on 确认在画" : "add-on 未确认")}");
                Print($"  实发：云量 {Clouds.CoverSent:0.##}｜底 {Clouds.ShapeSent.BaseM:0} m｜厚 {Clouds.ShapeSent.ThickM:0} m｜型 {Clouds.ShapeSent.Type:0.00}｜破 {Clouds.ShapeSent.Ragged:0.00}｜风 {Clouds.ShapeSent.Wind:0} m/s｜卷云 {Clouds.ShapeSent.Cirrus:0.00}｜塔状 {Clouds.ShapeSent.Towers:0.00}｜密度 {Clouds.DensitySent:0.##}");
                Print($"  天气 {Clouds.Weather}｜区域 {Clouds.Zone}｜形状表 {(Config.CloudTypes ? "开（逐天气）" : "关（一层板兜底值）")}");
                Print($"  安全模式：{(Config.CloudSafeMode ? "开（只写 Clouds 段，云影/中层云暂不碰）" : "关（云影 + 中层云也写）")}");
                Print($"  参数：密度倍率 {Config.CloudDensity:0.##}｜{Config.CloudSteps} 步｜太阳 {Config.CloudSun:0.##}｜天空 {Config.CloudSky:0.##}｜淡出 {Config.CloudFadeKm:0} km｜云量偏移 {Config.CloudCoverOffset:0.##}｜每帧全分辨率 {(Config.CloudEvery ? "开" : "关")}");
                Print("  现场调：/lwlite clouds preset light|standard|high｜density 1.7｜steps 63｜sun 1.4｜sky 1.2｜cover 0.1｜fade 59｜ragged 0.59｜towers 1.0｜far 0.24｜cirrus 0.38｜banks 0.6｜types on|off｜every on|off");
                Print("  参数：/lwlite clouds on|off。云在 ReShade add-on 里渲染，这里只喂参数。设置窗口（/lwlite ui）里也有全套滑杆。");
                break;

            case "clouds on":
                Config.EnableClouds = true; Save();
                Print("体积云：开（参数已写入 Local\\Lightwarden.Atmos.v1）");
                break;

            case "clouds off":
                Config.EnableClouds = false; Save();
                Print("体积云：关（add-on 不再插入云，游戏自己的云恢复）");
                break;

            case "shadow on":
                Config.EnableShadowRes = true; Save();
                Print("阴影图加大：开（需切一次画质或重进区域才会重建）");
                break;

            case "shadow off":
                Config.EnableShadowRes = false; Save();
                Print("阴影图加大：关（已建好的大图要等游戏自己重建）");
                break;

            case "gear":
                Print($"盔甲金属反射：{Gear.Status}");
                Print($"  add-on 回执：0x{Gear.GearStatus:X8}｜{(Gear.GearLive ? "add-on 有这套功能" : "add-on 没这功能（需要 1.0+）")}｜{(Gear.GearDrawing ? $"这一帧画了 {Gear.GearDrawn} 个装备" : "这一帧没画")}");
                Print("  " + Gear.GearText());
                Print($"  反射管线 refl：{(Config.GearReflection ? "开" : "关")}｜{(ReflLast.Ok ? (ReflLast.Idle ? $"内存里本来就是 {ReflLast.After}，没动" : $"已写入 {ReflLast.Before} → {ReflLast.After}") : "未写：" + (ReflLast.Why.Length > 0 ? ReflLast.Why : "还没试过"))}");
                Print($"  参数：抛光 {Config.GearPolish:0.00}｜反射 x{Config.GearShine:0.00}｜头发 {Config.HairPolish:0.00}｜老金属按新的算 {(Config.OlderMetalLikeNewer ? "开" : "关")}");
                Print($"角色补光：{(Config.EnableCamLight ? "开" : "关")}｜目标 x{Gear.CamLightSent:0.00}（白天 {Config.CamLight:0.00} / 夜里 {Config.CamLightNight:0.00}）｜回执 0x{Gear.CamStatus:X8}");
                Print("  " + Gear.CamText());
                Print("  调：/lwlite gear polish 0.8 | shine 1.3 | hair 0.76 | cam 0.53 | camnight 0.21 | on|off | camlight on|off");
                break;

            case "gear on":
                Config.EnableGear = true; Save();
                Print("盔甲金属反射：开（参数已写入 Gear 区 280..304）");
                break;

            case "gear off":
                Config.EnableGear = false; Save();
                Print("盔甲金属反射：关（抛光 0 / 反射 x1 / 头发 0 —— 交回游戏自己的材质，不是把金属变黑）");
                break;

            case "camlight on":
                Config.EnableCamLight = true; Save();
                Print("角色补光：开");
                break;

            case "camlight off":
                Config.EnableCamLight = false; Save();
                Print("角色补光：关（补光写回 x1.00 = 游戏自己的值，眼睛与轮廓光不接管）");
                break;

            case "char":
                {
                    var f = Game.ShadowBridge.Read();
                    Print($"角色部分（同一块大结构，只翻开关）");
                    Print($"  皮肤次表面 {(Config.SkinSubsurface ? "开" : "关")}｜{SkinLast.Text("皮肤次表面")}");
                    Print($"    大结构 SkinEnabled={(f.Exists ? f.SkinEnabled.ToString() : "?")}｜画了 {f.SkinDraws}｜status 0x{f.SkinStatus:X8}");
                    Print($"  皮肤透光   {(Config.SkinTransmission ? "开" : "关")}｜{TransLast.Text("皮肤透光")}");
                    Print($"    大结构 TransFlags=0x{(f.Exists ? f.TransFlags : 0):X8}｜画了 {f.TransDrawn}");
                    Print($"  头发透光   {(Config.HairTransmission ? "开" : "关")}｜{HairLast.Text("头发透光")}");
                    Print($"    大结构 HairFlags=0x{(f.Exists ? f.HairFlags : 0):X8}｜半透 {f.HairSemiDrawn}｜深度 status {f.HairDepthStatus}");
                    Print($"  胶囊阴影   {(Config.CapsuleShadows ? "开" : "关")}｜{CapsuleLast.Text("胶囊阴影")}");
                    Print($"    大结构 CapsuleFlags=0x{(f.Exists ? f.CapsuleFlags : 0):X8}｜画了 {f.CapsuleDrawn}");
                    Print("  强度/质量/半径用的是你在原版 Lightwarden 里保存的值 —— 我们只决定开不开。");
                    Print("  调：/lwlite char skin|trans|hair|capsule on|off");
                }
                break;

            case "water":
                {
                    var f = Game.ShadowBridge.Read();
                    Print($"水面：反射 {(Config.WaterReflection ? "开" : "关")}｜{WaterLast.Text("水面反射")}");
                    Print($"  大结构 ReflWater={(f.Exists ? f.ReflWater.ToString() : "?")}｜回执 做了 {f.WaterRuns} 次｜替补 {f.WaterSubst}");
                    Print($"  内存现值：粗糙 {f.WaterRough:0.000}｜清晰 {f.WaterSharp:0}｜波纹 {f.WaterRipple:0.00}｜雾 {f.WaterHaze:0.00}｜天空 {f.WaterSky:0.00}");
                    Print($"  接管数值 {(Config.TakeWaterValues ? "开" : "关")}｜{WaterValsLast.Text("水面数值")}"
                        + $"｜配置 粗糙 {Config.WaterRough:0.000} / 清晰 {Config.WaterSharp:0} / 波纹 {Config.WaterRipple:0.0}");
                    Print($"  PlanarFlags=0x{(f.Exists ? f.PlanarFlags : 0):X8}（平面反射没接：那是十几个子位拼的字，只翻 bit0 不合法）");
                    Print("  调：/lwlite water refl on|off｜take on|off｜rough 0.05｜sharp 30｜ripple 4");
                }
                break;

            case "dof":
                foreach (var line in Game.ShadowBridge.Describe().Split('\n'))
                    if (line.Length > 0) Print(line);
                Print($"我们写的 refl：{(Config.GearReflection ? "开" : "关")}｜{(ReflLast.Ok ? (ReflLast.Idle ? $"内存里本来就是 {ReflLast.After}，没动 seq" : $"已写入 {ReflLast.Before} → {ReflLast.After}") : "未写：" + (ReflLast.Why.Length > 0 ? ReflLast.Why : "还没试过"))}");
                Print("参数：/lwlite dof dump —— 把那 2976 字节原样写成文件（只读，不碰内存）");
                break;

            case "dof dump":
                {
                    var path = Game.ShadowBridge.Dump();
                    Print(path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                        ? "大结构已落盘：" + path
                        : path);
                }
                break;

            case "report":
                Print("诊断报告已写入：" + Report.Write(this));
                break;

            case "hud":
                Config.ShowHud = !Config.ShowHud; Save();
                Print($"HUD {(Config.ShowHud ? "开" : "关")}");
                break;

            case "ui":
            case "config":
                OpenConfig();
                break;

            default:
                Print($"未知子命令 '{raw}'。可用：status / sun on|off / shadow on|off / clouds / clouds on|off / clouds preset <档> / gear / gear on|off / camlight on|off / char / char <键> on|off / water / water <键> <值> / dof / dof dump / steps / ik / ik test / ik on|off / report / hud / ui");
                break;
        }
    }

    /// <summary>
    /// 体积云的三档预设。0 = 轻量（省显卡）/ 1 = 标准（原版出货预设）/ 2 = 高清。
    ///
    /// 「标准」同时充当"恢复预设"：它把 12 个云参数全部写回 ShippedPresets 里的值。
    /// 只改参数，不动 EnableClouds —— 按档位不等于顺手帮你把云打开或关掉。
    /// </summary>
    internal void ApplyCloudPreset(int level)
    {
        switch (level)
        {
            case 0:
                Config.CloudSteps = 32;
                Config.CloudDensity = 1.2f;
                Config.CloudEvery = false;
                Config.CloudCirrus = false;
                Config.CloudBanks = false;
                Print("体积云档位：轻量（32 步 / 密度 1.2 / 不逐帧全分辨率 / 关卷云与云堤）");
                break;

            case 2:
                Config.CloudSteps = 96;
                Config.CloudDensity = 1.9f;
                Config.CloudEvery = true;
                Config.CloudCirrus = true;
                Config.CloudBanks = true;
                Config.CloudTypes = true;
                Print("体积云档位：高清（96 步 / 密度 1.9 / 每帧全分辨率）—— 更吃显卡");
                break;

            default:
                Config.CloudTypes = true;
                Config.CloudSteps = 63;
                Config.CloudDensity = 1.7f;
                Config.CloudFadeKm = 59f;
                Config.CloudRagged = 0.59f;
                Config.CloudTowersHeight = 1f;
                Config.CloudTowersFar = 0.24f;
                Config.CloudCirrus = true;
                Config.CloudCirrusAmount = 0.38f;
                Config.CloudCirrusHeight = 15000f;
                Config.CloudBanks = true;
                Config.CloudBanksAmount = 0.6f;
                Config.CloudSun = 1.39f;
                Config.CloudSky = 1.22f;
                Config.CloudCoverOffset = 0f;
                Config.CloudEvery = true;
                Print("体积云档位：标准（原版出货预设：63 步 / 密度 1.7 / 破碎 0.59 / 卷云 0.38 / 云堤 0.6）");
                break;
        }
        Save();
    }

    public string StatusLine() =>
        $"v{VersionText}｜太阳={(Config.EnableTrueSun ? "开" : "关")}｜阴影图={(Config.EnableShadowRes ? Config.ShadowSunWidth.ToString() : "原值")}｜IK={(Config.EnableFootIk ? "开" : "关")}｜云={(Config.EnableClouds ? $"{Config.CloudSteps}步" : "关")}";

    internal static void Print(string msg)
    {
        try { ChatGui.Print($"[LWLite] {msg}"); }
        catch (Exception ex)
        {
            Log.Error(ex, "[LWLite] 聊天输出失败");
            try { CommandManager.ProcessCommand($"/echo [LWLite] {msg}"); } catch { }
        }
    }

    public void OpenConfig()
    {
        if (mainWindow is not null) mainWindow.IsOpen = true;
    }

    public void Save()
    {
        try { PluginInterface.SavePluginConfig(Config); }
        catch (Exception ex) { Log.Error(ex, "[LWLite] 保存配置失败"); }
    }

    public void Dispose()
    {
        try { Framework.Update -= OnTick; } catch { }
        try { Feet.Dispose(); } catch (Exception ex) { Log.Error(ex, "[LWLite] 关闭足部IK失败"); }
        try { Steps.Dispose(); } catch (Exception ex) { Log.Error(ex, "[LWLite] 关闭台阶平滑失败"); }
        try { Sun.Dispose(); } catch (Exception ex) { Log.Error(ex, "[LWLite] 关闭太阳钩子失败"); }
        try { Shadows.Dispose(); } catch (Exception ex) { Log.Error(ex, "[LWLite] 关闭阴影图钩子失败"); }
        try { Clouds.Dispose(); } catch (Exception ex) { Log.Error(ex, "[LWLite] 关闭体积云失败"); }
        try { Gear.Dispose(); } catch (Exception ex) { Log.Error(ex, "[LWLite] 关闭盔甲/角色补光失败"); }

        CommandManager.RemoveHandler(CommandName);
        try
        {
            PluginInterface.UiBuilder.Draw -= DrawUi;
            PluginInterface.UiBuilder.OpenConfigUi -= OpenConfig;
            PluginInterface.UiBuilder.OpenMainUi -= OpenConfig;
            WindowSystem.RemoveAllWindows();
        }
        catch { }

        Diag.Write("已卸载");
        Log.Information("[LWLite] 已卸载");
    }
}
