using System;
using System.Collections.Generic;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using Slk.Character;
using Slk.Windows;

namespace Slk;

/// <summary>
/// Slk 0.10.0 —— 从 lwlite 独立出来的足部 IK 插件（开发版，带实时调参面板）。
/// 原 lwlite 的足部 IK 部分（FootIk / FootPlan / LegIk / 精确碰撞网格 / 扫描预览）；
/// 台阶平滑已移除，太阳/阴影留在 lwlite。命令：/slk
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
    [PluginService] internal static IDataManager DataManager { get; private set; } = null!;

    public const string CommandName = "/slk";

    public Configuration Config { get; }
    public string Name => "Slk";
    public static string VersionText { get; private set; } = "0.0.0.0";

    internal readonly FootIk Feet = new();

    public readonly WindowSystem WindowSystem = new("Slk");
    private readonly MainWindow mainWindow;
    private readonly HudWindow hudWindow;

    private readonly HashSet<string> loggedOnce = new();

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
            Log.Error(ex, "[Slk] 读取配置失败，使用默认值");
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
            Log.Error(ex, "[Slk] 界面初始化失败");
            mainWindow = null!;
            hudWindow = null!;
        }

        CommandManager.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = "Slk 足部IK（开发版）：/slk（打开设置/调参窗口）| status | on|off | sig | addr <rva> | test | lift <cm> | lowreach <秒> | exact on|off | scan on|off | hud | ui",
        });

        try { Feet.Attach(GameInterop, SigScanner); } catch (Exception ex) { Log.Error(ex, "[Slk] 挂接游戏服务失败"); }

        try { Feet.AttachWorld(Log, DataManager); } catch (Exception ex) { Log.Error(ex, "[Slk] 挂接模型地面失败"); }

        Framework.Update += OnTick;

        Diag.Write("构造完成");
        Log.Information($"[Slk] 已加载 v{VersionText}（独立足部 IK，原 lwlite 的 IK 部分）");
    }

    private void Migrate()
    {
        if (Config.Version < 1) { Config.Version = 1; }
        Config.Dev ??= new DevTuning();
        Save();
    }

    private void OnTick(IFramework framework)
    {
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
        catch (Exception ex) { LogOnce("state", ex, "[Slk] 读游戏状态失败"); }

        try
        {
            var dev = Config.Dev ??= new DevTuning();
            Feet.Configure(dev);
            Feet.RollStrength = Config.FootIkRoll ? 1f : 0f;
            Feet.SoftKnee = Config.FootIkSoftKnee;
            Feet.DebugBoost = Math.Clamp(Config.FootIkDebugBoost, 1f, 6f);
            Feet.Response = Math.Clamp(Config.FootIkResponse, 0.25f, 4f);
            Feet.RayFilter = Config.FootIkRayFilter;
            Feet.RootSeen = Config.FootIkRootSeen;
            Feet.LowGround = false;
            Feet.LowReachTime = Config.FootIkLowReachTime;
            Feet.ExactMesh = Config.FootIkExactMesh;
            Feet.StairsOn = Config.FootIkStairs;
            Feet.Territory = (ushort)ClientState.TerritoryType;
            Feet.Frame(GameInterop, SigScanner,
                       Config.EnableFootIk && !busy && !ClientState.IsGPosing,
                       Config.FootIkOthers && !busy,
                       Config.FootIkSkirt,
                       dt, aloft,
                       Config.FootIkEmotes,
                       Config.FootIkWalk);
            Feet.TickScan(Config.FootIkScanPreview && loggedIn && !busy && !ClientState.IsGPosing);
        }
        catch (Exception ex) { LogOnce("feet", ex, "[Slk] 足部IK模块异常"); }
    }

    private void DrawUi()
    {
        WindowSystem.Draw();
        if (!Config.FootIkScanPreview) return;
        try { Feet.DrawScan(GameGui); }
        catch (Exception ex) { LogOnce("ikscan", ex, "[Slk] IK 扫描预览绘制失败"); }
    }

    private void LogOnce(string key, Exception ex, string what)
    {
        if (!loggedOnce.Add(key)) return;
        Log.Error(ex, what + "（每个模块只记一次）");
    }

    private void OnCommand(string command, string args)
    {
        var raw = (args ?? string.Empty).Trim();
        var a = raw.ToLowerInvariant();

        if (a.StartsWith("ik lift ", StringComparison.Ordinal) || a.StartsWith("lift ", StringComparison.Ordinal))
        {
            var txt = raw[(raw.IndexOf('l') + 5)..].Trim();
            if (txt.EndsWith("cm", StringComparison.OrdinalIgnoreCase)) txt = txt[..^2].Trim();
            if (float.TryParse(txt, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var cm)
                && cm >= 0f && cm <= 40f)
            {
                Feet.DebugLift = cm / 100f;
                Print(cm <= 0f ? "模拟抬高：关" : $"模拟抬高：左脚地面 +{cm:0.#} cm（/slk lift 0 关）");
            }
            else Print("用法：/slk lift <0~40，单位厘米>");
            return;
        }

        if (a.StartsWith("lowreach ", StringComparison.Ordinal))
        {
            var txt = raw[9..].Trim();
            if (txt.EndsWith("s", StringComparison.OrdinalIgnoreCase)) txt = txt[..^1].Trim();
            if (float.TryParse(txt, System.Globalization.NumberStyles.Float,
                               System.Globalization.CultureInfo.InvariantCulture, out var sec))
            {
                Config.FootIkLowReachTime = Math.Clamp(sec, 0.05f, 1.5f);
                Save();
                Print($"低点悬空脚吸脚时间 = {Config.FootIkLowReachTime:0.##} s");
            }
            else Print("用法：/slk lowreach <0.05~1.5，单位秒>");
            return;
        }

        if (a.StartsWith("addr ", StringComparison.Ordinal))
        {
            var txt = raw[5..].Trim();
            if (txt.StartsWith("0x", StringComparison.OrdinalIgnoreCase)) txt = txt[2..];
            if (long.TryParse(txt, System.Globalization.NumberStyles.HexNumber,
                              System.Globalization.CultureInfo.InvariantCulture, out var rva) && rva >= 0)
                Print(Feet.Retry(rva));
            else Print("用法：/slk addr 0xD486A（十六进制 RVA，0 回到自动定位）");
            return;
        }

        switch (a)
        {
            case "":
            case "help":
                OpenConfig();
                Print("status | on|off | sig | addr <rva> | test | lift <cm> | lowreach <秒> | exact on|off | scan on|off | hud | ui");
                break;

            case "status":
                Print($"Slk v{VersionText}｜足部IK={(Config.EnableFootIk ? "开" : "关")}｜角色 {Feet.Characters}｜本帧修正 {Feet.Adjusting}｜钩子 {Feet.GetHookCalls()}");
                Print(Feet.Funnel());
                Print(Feet.Live());
                Print($"钩子={Feet.Status}｜保持 {Feet.KeptOk}/{Feet.KeptOf}");
                break;

            case "on":
                Config.EnableFootIk = true; Save();
                Print("足部 IK：开");
                break;

            case "off":
                Config.EnableFootIk = false; Save();
                Feet.Release();
                Print("足部 IK：关");
                break;

            case "sig":
                Print("── Slk IK 定位诊断 ──");
                foreach (var line in FootIk.SigReport().Split('\n')) Print(line);
                break;

            case "test":
                {
                    var p = ObjectTable.LocalPlayer;
                    Print(p == null ? "先登入" : Feet.ForceTestAt(p.Address));
                }
                break;

            case "exact on":
                Config.FootIkExactMesh = true; Save();
                Print("精确碰撞网格：开");
                break;

            case "exact off":
                Config.FootIkExactMesh = false; Save();
                Print("精确碰撞网格：关（回退射线）");
                break;

            case "scan on":
                Config.FootIkScanPreview = true; Save();
                Print("IK 实时扫描预览：开");
                break;

            case "scan off":
                Config.FootIkScanPreview = false; Save();
                Print("IK 实时扫描预览：关");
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
                Print($"未知子命令 '{raw}'。可用：status / on|off / sig / addr / test / lift / lowreach / exact / scan / hud / ui");
                break;
        }
    }

    internal static void Print(string msg)
    {
        try { ChatGui.Print($"[Slk] {msg}"); }
        catch (Exception ex)
        {
            Log.Error(ex, "[Slk] 聊天输出失败");
            try { CommandManager.ProcessCommand($"/echo [Slk] {msg}"); } catch { }
        }
    }

    public void OpenConfig()
    {
        if (mainWindow is not null) mainWindow.IsOpen = true;
    }

    public void Save()
    {
        try { PluginInterface.SavePluginConfig(Config); }
        catch (Exception ex) { Log.Error(ex, "[Slk] 保存配置失败"); }
    }

    public void Dispose()
    {
        try { Framework.Update -= OnTick; } catch { }
        try { Feet.Dispose(); } catch (Exception ex) { Log.Error(ex, "[Slk] 关闭足部IK失败"); }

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
        Log.Information("[Slk] 已卸载");
    }
}
