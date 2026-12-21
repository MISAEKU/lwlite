using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using LightwardenLite.Game;
using LightwardenLite.Windows;

namespace LightwardenLite;

/// <summary>
/// lwlite 0.10.x —— 彻底脱离 Lightwarden.addon64 与旧版 Lightwarden 插件。
///
/// 只保留两项完全独立、只改游戏自己状态的功能：
///   ① 真实太阳方向（Game/TrueSun.cs + OvercastLift.cs）；
///   ② 太阳阴影图尺寸（Game/ShadowMaps.cs）。
///
/// 足部 IK（原 Character/FootIk.cs 等）已在 0.10 独立为 Slk 插件（仓库内 Slk/ 子项目），
/// 台阶平滑已移除。体积云、盔甲/角色补光、角色透光、水面、软阴影、AO/GI 等依赖闭源 add-on 的功能更早已移除。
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

    public const string CommandName = "/lwlite";

    public Configuration Config { get; }
    public string Name => "lwlite";
    public static string VersionText { get; private set; } = "0.0.0.0";

    internal readonly TrueSun Sun = new();
    internal readonly ShadowMaps Shadows = new();

    public readonly WindowSystem WindowSystem = new("LightwardenLite");
    private readonly MainWindow mainWindow;
    private readonly HudWindow hudWindow;

    private readonly HashSet<string> loggedOnce = new();
    private int saveMark = -1;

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
            Log.Error(ex, "[lwlite] 读取配置失败，使用默认值");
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
            Log.Error(ex, "[lwlite] 界面初始化失败");
            mainWindow = null!;
            hudWindow = null!;
        }

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "lwlite：/lwlite（打开设置窗口）| status | sun on/off | light | shadow on/off | sig | report | hud | ui。足部 IK 已独立为 Slk（/slk）。",
        });

        Framework.Update += OnTick;

        Diag.Write("构造完成");
        Log.Information($"[lwlite] 已加载 v{VersionText}（真实太阳 + 阴影图尺寸；足部 IK 已独立为 Slk；不依赖 add-on）");
    }

    private void Migrate()
    {
        // v5：v4 及更早默认全关 —— 一律回到稳定默认。
        if (Config.Version < 5)
        {
            Config.Version = 5;
            Config.EnableTrueSun = true;
            Config.SunMinElevation = 15f;
            Config.SunAmount = 1f;
            Log.Information("[lwlite] 配置已迁移到 v5：真实太阳默认开启");
        }

        // v6~v11 曾写入云/盔甲/角色/水面字段；这些字段已从 Configuration 删除，
        // 旧 JSON 里的残留会被 Newtonsoft 忽略，这里只推进版本号。
        if (Config.Version < 12)
        {
            Config.Version = 12;
        }

        // v13：移除所有依赖 Lightwarden.addon64 / 旧 Lightwarden 插件心跳的功能。
        if (Config.Version < 13)
        {
            Config.Version = 13;
            Log.Information("[lwlite] 配置已迁移到 v13：移除体积云 / 盔甲反射 / 角色补光 / 透光 / 水面 / 共享阴影结构");
        }

        // v14~v15：低地沉身实验被否决、0.9.1 开发版调参表 —— 字段都已删除，只推进版本号。
        if (Config.Version < 16)
        {
            Config.Version = 16;
            Log.Information("[lwlite] 配置已迁移到 v16：足部 IK 与台阶平滑已独立为 Slk 插件，旧配置里的 IK/台阶字段自动忽略");
        }

        if (Config.Version != saveMark) { Save(); saveMark = Config.Version; }
    }

    // ── 每帧 ──────────────────────────────────────────────────────────────────

    private void OnTick(IFramework framework)
    {
        // 每个模块各自 try：一个模块出错不影响其他模块。
        var loggedIn = false;
        var busy = true;
        try
        {
            loggedIn = ClientState.IsLoggedIn && ObjectTable.LocalPlayer != null;
            var betweenAreas = Conditions[ConditionFlag.BetweenAreas] || Conditions[ConditionFlag.BetweenAreas51];
            busy = !loggedIn || betweenAreas;
        }
        catch (Exception ex) { LogOnce("state", ex, "[lwlite] 读游戏状态失败"); }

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
        catch (Exception ex) { LogOnce("sun", ex, "[lwlite] 太阳模块异常"); }

        try
        {
            Shadows.Tick(GameInterop, SigScanner, Config.EnableShadowRes && loggedIn, Config.ShadowSunWidth);
        }
        catch (Exception ex) { LogOnce("shadow", ex, "[lwlite] 阴影图模块异常"); }
    }

    private void DrawUi()
    {
        WindowSystem.Draw();
    }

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

        switch (a)
        {
            case "":
            case "help":
                OpenConfig();
                Print("status | sun on|off | light | shadow on|off | sig | report | hud | ui");
                break;

            case "status":
                Print(StatusLine());
                Print("太阳：" + Sun.Status);
                Print("阴影图：" + Shadows.Status);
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

            case "sig":
                Print("── 太阳 / 阴影图 定位诊断 ──");
                foreach (var line in TrueSun.SigReport().Split('\n')) Print("[太阳] " + line);
                foreach (var line in ShadowMaps.SigReport().Split('\n')) Print("[阴影] " + line);
                break;

            case "shadow on":
                Config.EnableShadowRes = true; Save();
                Print("阴影图加大：开（需切一次画质或重进区域才会重建）");
                break;

            case "shadow off":
                Config.EnableShadowRes = false; Save();
                Print("阴影图加大：关（已建好的大图要等游戏自己重建）");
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
                Print($"未知子命令 '{raw}'。可用：status / sun on|off / light / shadow on|off / sig / report / hud / ui（足部 IK 已独立为 Slk，用 /slk）");
                break;
        }
    }

    public string StatusLine() =>
        $"lwlite v{VersionText}｜太阳={(Config.EnableTrueSun ? "开" : "关")}｜阴影图={(Config.EnableShadowRes ? Config.ShadowSunWidth.ToString() : "原值")}";

    internal static void Print(string msg)
    {
        try { ChatGui.Print($"[lwlite] {msg}"); }
        catch (Exception ex)
        {
            Log.Error(ex, "[lwlite] 聊天输出失败");
            try { CommandManager.ProcessCommand($"/echo [lwlite] {msg}"); } catch { }
        }
    }

    public void OpenConfig()
    {
        if (mainWindow is not null) mainWindow.IsOpen = true;
    }

    public void Save()
    {
        try { PluginInterface.SavePluginConfig(Config); }
        catch (Exception ex) { Log.Error(ex, "[lwlite] 保存配置失败"); }
    }

    public void Dispose()
    {
        try { Framework.Update -= OnTick; } catch { }
        try { Sun.Dispose(); } catch (Exception ex) { Log.Error(ex, "[lwlite] 关闭太阳钩子失败"); }
        try { Shadows.Dispose(); } catch (Exception ex) { Log.Error(ex, "[lwlite] 关闭阴影图钩子失败"); }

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
        Log.Information("[lwlite] 已卸载");
    }
}
