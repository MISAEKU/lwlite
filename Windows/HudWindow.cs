using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LightwardenLite.Windows;

/// <summary>
/// 屏幕上的实时状态牌。
/// 存在的理由：这个插件的每一轮返工都是因为"开关点了到底有没有生效"看不出来。
/// 现在两件事各自的状态、钩子有没有扫到、IK 是不是真的在改骨骼、写回有没有被动画覆盖，全写在这。
/// </summary>
public sealed class HudWindow : Window
{
    private readonly Plugin plugin;

    public HudWindow(Plugin plugin)
        : base("Lightwarden Lite HUD###LWLiteHud",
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
        var feet = plugin.Feet;

        ImGui.TextDisabled($"Lightwarden Lite v{Plugin.VersionText}");
        ImGui.TextDisabled("（不接管像素：画面由游戏自己画，本插件只改光照方向与骨骼）");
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

        // ── 足部 IK ──
        Line("足部 IK", cfg.EnableFootIk ? "开" : "关");
        if (cfg.EnableFootIk)
        {
            Line("动画钩子", $"{feet.Status} · 调用 {feet.GetHookCalls()}");
            Line("角色", $"{feet.Characters} 个 · 本帧修正 {feet.Adjusting}");
            Line("最大抬起", $"{feet.LargestLift:0.###} m · 射线 {feet.RaysLastFrame}");
            Line("漏斗", feet.FunnelShort);
            // 这三个数决定「本来就该不动」还是「卡住了」：
            // 根地面 == 双脚地面时 raise 恒等于 0，修正量必然为 0 —— 那是设计，不是失效。
            Line("地面 mm", $"根 {Mm(feet.LastGRoot)} · 左 {Mm(feet.LastGHeelL)} · 右 {Mm(feet.LastGHeelR)}");
            Line("修正 mm", $"左 {Mm(feet.LastShiftL)} · 右 {Mm(feet.LastShiftR)} · 权重 {feet.LastW:0.00}");
            if (feet.DebugLift != 0f)
                Warn($"[模拟] 左脚地面被抬高 {feet.DebugLift * 100f:0.#} cm，其余逻辑未改");
            if (feet.KeptOf > 0) Line("写回保持", $"{feet.KeptOk}/{feet.KeptOf}");
            if (feet.Solved == 0 && feet.Characters > 0) Warn("钩子在了但还没解算过 —— 看看是不是站着不动（需要脚离地才动）");
            if (feet.KeptOf > 0 && feet.KeptOk == 0) Warn("写回的旋转下一帧就没了 —— 姿势被动画覆盖");
        }

        ImGui.Separator();

        // ── 台阶平滑 ──
        Line("台阶平滑", cfg.EnableStepSmooth ? "开" : "关");
        if (cfg.EnableStepSmooth)
        {
            Line("状态", $"{plugin.Steps.HookStatus} · 调用 {plugin.Steps.DrawCalls}");
            Line("台阶", $"跟踪 {plugin.Steps.Tracked} · 累计 {plugin.Steps.StepsTaken} · 最大 {plugin.Steps.Largest:0.###} m");
        }

        ImGui.Separator();

        // ── 体积云（这里的勾选框就是快捷开关，不用开设置窗口） ──
        var clouds = plugin.Clouds;
        var cloudOn = cfg.EnableClouds;
        if (ImGui.Checkbox("体积云##hudclouds", ref cloudOn)) { cfg.EnableClouds = cloudOn; plugin.Save(); }
        ImGui.SameLine(96);
        ImGui.TextDisabled(clouds.Rendering ? "在画"
            : clouds.Publishes == 0 ? "还没写"
            : clouds.AddonMinor == 0 ? "add-on 没在跑"
            : "已写入，未回报");
        if (cfg.EnableClouds)
        {
            Line("云量", $"{clouds.CoverSent:0.00} · 天气 {clouds.Weather}");
            Line("形状", $"底 {clouds.ShapeSent.BaseM:0} m · 厚 {clouds.ShapeSent.ThickM:0} m"
                       + (cfg.CloudTypes ? "" : "（一层板）"));
            Line("密度", $"{clouds.DensitySent:0.00} · {cfg.CloudSteps} 步");
        }

        ImGui.Separator();

        // ── 盔甲反射 + 角色补光 ──
        var gear = plugin.Gear;
        var gearOn = cfg.EnableGear;
        if (ImGui.Checkbox("盔甲反射##hudgear", ref gearOn)) { cfg.EnableGear = gearOn; plugin.Save(); }
        if (cfg.EnableGear)
        {
            Line("装备", $"抛光 {cfg.GearPolish:0.00} · 反射 x{cfg.GearShine:0.00}");
            var rw = plugin.ReflLast;
            Line("管线", rw.Ok ? (rw.Idle ? "refl 已在目标值" : $"refl 已写 {rw.Before}→{rw.After}") : "refl 未写：" + rw.Why);
            Line("回执", gear.GearDrawing ? $"这一帧 {gear.GearDrawn} 个装备重画" : "这一帧没画");
        }
        var camOn = cfg.EnableCamLight;
        if (ImGui.Checkbox("角色补光##hudcam", ref camOn)) { cfg.EnableCamLight = camOn; plugin.Save(); }
        if (cfg.EnableCamLight)
            Line("补光", $"x{gear.CamLightSent:0.00} · {(gear.CamScaled > 0 ? $"{gear.CamScaled} 个角色" : "没画角色")}");

        ImGui.Separator();
        ImGui.TextDisabled("/lwlite report  → 写诊断报告文件");
        ImGui.TextDisabled("/lwlite hud     → 隐藏本牌");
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
