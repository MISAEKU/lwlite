using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using Slk.Character;

namespace Slk.Windows;

/// <summary>Slk 屏幕状态牌：足部 IK 的实时状态。</summary>
public sealed class HudWindow : Window
{
    private readonly Plugin plugin;

    public HudWindow(Plugin plugin)
        : base("Slk HUD###SlkHud",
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
        var feet = plugin.Feet;

        ImGui.TextDisabled($"Slk v{Plugin.VersionText} · 足部 IK");
        ImGui.Separator();

        Line("足部 IK", cfg.EnableFootIk ? "开" : "关");
        if (cfg.EnableFootIk)
        {
            Line("动画钩子", $"{feet.Status} · 调用 {feet.GetHookCalls()}");
            Line("角色", $"{feet.Characters} 个 · 本帧修正 {feet.Adjusting}");
            Line("最大抬起", $"{feet.LargestLift:0.###} m · 射线 {feet.RaysLastFrame}");
            Line("漏斗", feet.FunnelShort);
            Line("地面 mm", $"根 {Mm(feet.LastGRoot)} · 左 {Mm(feet.LastGHeelL)} · 右 {Mm(feet.LastGHeelR)}");
            Line("修正 mm", $"左 {Mm(feet.LastShiftL)} · 右 {Mm(feet.LastShiftR)} · 权重 {feet.LastW:0.00}");
            if (cfg.FootIkStairs)
                Line("台阶", $"路径 {Mm(feet.LastStair)} · 飞越 {feet.LastFlight:0.00} · 坡 {feet.LastGrade:0.00} · 钉 左{(feet.LastPinnedL ? "是" : "否")}右{(feet.LastPinnedR ? "是" : "否")} · 预测 {feet.LastStepPredictions}");
            if (feet.DebugLift != 0f)
                Warn($"[模拟] 左脚地面被抬高 {feet.DebugLift * 100f:0.#} cm");
            if (feet.KeptOf > 0) Line("写回保持", $"{feet.KeptOk}/{feet.KeptOf}");
            if (feet.Solved == 0 && feet.Characters > 0) Warn("钩子在了但还没解算过（站着不动需要脚离地才动）");
            if (feet.KeptOf > 0 && feet.KeptOk == 0) Warn("写回的旋转下一帧就没了（姿势被动画覆盖）");
        }

        ImGui.Separator();
        ImGui.TextDisabled("/slk ui  → 打开设置/调参");
        ImGui.TextDisabled("/slk hud → 隐藏本牌");
    }

    private static string Mm(float v) => float.IsFinite(v) ? (v * 1000f).ToString("0") : "无";

    private static void Line(string k, string v)
    {
        ImGui.TextDisabled(k);
        ImGui.SameLine(96);
        ImGui.TextUnformatted(v);
    }

    private static void Warn(string text)
    {
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(1f, 0.45f, 0.35f, 1f));
        ImGui.TextWrapped(text);
        ImGui.PopStyleColor();
    }
}
