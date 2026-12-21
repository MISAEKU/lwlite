using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LightwardenLite.Windows;

/// <summary>
/// lwlite 屏幕上的实时状态牌（真实太阳方向 + 阴影图尺寸）。
/// 足部 IK 的状态牌在 Slk 插件里。
/// </summary>
public sealed class HudWindow : Window
{
    private readonly Plugin plugin;

    public HudWindow(Plugin plugin)
        : base("lwlite HUD###LWLiteHud",
               ImGuiWindowFlags.NoTitleBar | ImGuiWindowFlags.NoResize | ImGuiWindowFlags.AlwaysAutoResize |
               ImGuiWindowFlags.NoFocusOnAppearing | ImGuiWindowFlags.NoNav | ImGuiWindowFlags.NoSavedSettings)
    {
        this.plugin = plugin;
        Position = new Vector2(24, 120);
        PositionCondition = ImGuiCond.FirstUseEver;
    }

    public override bool DrawConditions() => plugin.Config.ShowHud;

    public override void Draw()
    {
        var cfg = plugin.Config;
        var sun = plugin.Sun;

        ImGui.TextDisabled($"lwlite v{Plugin.VersionText}");
        ImGui.TextDisabled("（不接管像素：只改光照方向与阴影参数，不依赖 add-on）");
        ImGui.Separator();

        // ── 太阳 ──
        Line("真实太阳", cfg.EnableTrueSun ? "开" : "关");
        if (cfg.EnableTrueSun)
        {
            Line("光仰角", $"{sun.GameElevation:0.#}° → {sun.UsedElevation:0.#}°");
            Line("天上太阳", float.IsFinite(sun.SkyElevation) ? $"{sun.SkyElevation:0.#}°" : "读不到");
            if (sun.LiftDegrees > 0.05f)
                Line("阴天抬升", $"+{sun.LiftDegrees:0.#}°（天气 {sun.Weather}，云量 {sun.Cover:0.00}）");
            Line("钩子", $"调用 {sun.GetHookCalls()} · 匹配 {sun.GetMatched()} · 改写 {sun.GetWrites()}");
            ImGui.TextWrapped(sun.Status + (sun.Gliding ? "（滑行中）" : ""));
        }

        ImGui.Separator();

        // ── 阴影图 ──
        Line("阴影图", cfg.EnableShadowRes ? "加大" : "游戏原值");
        if (cfg.EnableShadowRes)
        {
            Line("尺寸", plugin.Shadows.RequestW > 0
                ? $"请求 {plugin.Shadows.RequestW}×{plugin.Shadows.RequestH} / 实际 {plugin.Shadows.ActualW}×{plugin.Shadows.ActualH}"
                : "还没重建过（切一次画质或重进区域）");
        }

        ImGui.Separator();
        ImGui.TextDisabled("/lwlite report  → 写诊断报告文件");
        ImGui.TextDisabled("/lwlite hud     → 隐藏本牌");
    }

    private static void Line(string k, string v)
    {
        ImGui.TextDisabled(k);
        ImGui.SameLine(96);
        ImGui.TextUnformatted(v);
    }
}
