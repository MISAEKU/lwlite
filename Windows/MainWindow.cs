using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LightwardenLite.Windows;

/// <summary>
/// lwlite 设置窗口：真实太阳方向 + 阴影图尺寸 + 命名预设。
/// 每个参数都带：影响说明、越大越/越小越、单独「重置」回预设值。
/// 足部 IK 已独立为 Slk 插件（/slk 打开它的设置与调参窗口）。
/// </summary>
public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private string presetName = "";
    private string selectedPreset = "";

    public MainWindow(Plugin plugin)
        : base("lwlite###LWLiteMain", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        Size = new Vector2(780, 860);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var cfg = plugin.Config;
        cfg.Presets ??= new();

        ImGui.TextDisabled($"lwlite v{Plugin.VersionText} · 只写游戏自己的状态，不接管任何像素，不依赖 add-on");
        ImGui.TextDisabled("足部 IK 已独立为 Slk 插件（/slk 打开它的设置与调参窗口）。每个参数下的「重置」= 回到该参数的预设值。");
        ImGui.Separator();

        // ── 真实太阳方向 ──
        if (ImGui.CollapsingHeader("真实太阳方向（阴影跟着太阳走）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Check("启用", "sun", ref cfg.EnableTrueSun, true,
                "是否把游戏的光照方向改写成指向天上看得见的太阳。开 = 阴影跟着太阳走；关 = 完全用游戏自己的打光角度。");

            Sl("最低仰角 (°)", "minel", ref cfg.SunMinElevation, 1f, 60f, "%.0f", 15f,
                "太阳方向被托住的最低仰角（天上太阳低于此值时按此角度算，避免光贴地平线）。",
                "越大越：太阳被托得越高、影子越短；越小越：允许光更低、斜阳影子越长。15° = 原版默认。");

            Sl("改写强度", "amount", ref cfg.SunAmount, 0f, 1f, "%.2f", 1f,
                "游戏原光角与天上真实太阳方向的混合比例。",
                "越大越：越贴近天上真实太阳方向；越小越：越接近游戏原版打光。0 = 完全用游戏，1 = 完全用太阳。");

            Sl("滑行时间常数 (s)", "smooth", ref cfg.SunSmoothSeconds, 0f, 1.5f, "%.2f", 0.35f,
                "太阳方向突变时影子转向的平滑时间常数。",
                "越大越：影子转向越慢越缓（拖沓）；越小越：越紧跟游戏；0 = 瞬间切换（会一顿一顿）。");

            ImGui.Spacing();
            ImGui.TextDisabled("── 阴天与黄昏 ──");

            Check("阴天把光抬向天顶", "ov", ref cfg.EnableOvercastLift, true,
                "阴天时按云量把光照方向往天顶抬，避免像聚光灯斜射。开 = 阴天影子更短更软；关 = 保持原方向。");

            Sl("阴天抬升强度", "ovamt", ref cfg.OvercastLiftAmount, 0f, 1f, "%.2f", 0.6f,
                "按云量把光往天顶抬的力度。",
                "越大越：阴天光越接近垂直、影子越短越软；越小越：越接近原方向。0 = 不抬，1 = 按云量抬满。");

            Sl("抬升后离天顶至少 (°)", "ovleast", ref cfg.OvercastLeastFromUp, 0f, 60f, "%.0f", 8f,
                "抬升后光方向离正上方至少保留的角度（完全垂直就没有影子）。",
                "越大越：光越斜、影子越长；越小越：越接近垂直、影子越短越淡。8° = 原版值。");

            Sl("黄昏额外抬升", "dusk", ref cfg.DuskLiftStrength, 0f, 1f, "%.2f", 0f,
                "太阳很低时额外把光往天上收的力度（压掉低角度阴影锯齿）。",
                "越大越：黄昏光越抬高、锯齿越少（也越放弃长影子）；越小越：越保留长影子。默认 0。");

            Sl("黄昏判定角度 (°)", "duskband", ref cfg.DuskLiftBand, 1f, 60f, "%.0f", 20f,
                "太阳低于此角度就算「黄昏」并启用额外抬升。",
                "越大越：更早进入黄昏抬升（范围更宽）；越小越：只在太阳极低时才抬。");

            ImGui.Spacing();
            ImGui.TextWrapped("状态：" + plugin.Sun.Status);
            ImGui.TextDisabled($"钩子：{plugin.Sun.HookStatus}｜调用 {plugin.Sun.GetHookCalls()}｜指针匹配 {plugin.Sun.GetMatched()}｜改写 {plugin.Sun.GetWrites()}");
            ImGui.TextDisabled($"天气 {plugin.Sun.Weather}｜云量 {plugin.Sun.Cover:0.00}｜因抬升多抬 {plugin.Sun.LiftDegrees:0.#}°");
        }

        // ── 阴影图尺寸 ──
        if (ImGui.CollapsingHeader("太阳阴影图尺寸", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Check("加大太阳阴影图", "shadow", ref cfg.EnableShadowRes, true,
                "是否在游戏初始化阴影图时改写尺寸参数（不自己造纹理）。开 = 更清晰阴影（需切画质或重进区域重建）；关 = 游戏原值。");

            ImGui.SetNextItemWidth(300);
            if (ImGui.SliderInt("宽度##shadoww", ref cfg.ShadowSunWidth, 2048, 3264))
                plugin.Save();
            ImGui.SameLine();
            if (ImGui.SmallButton("重置##r_shadoww")) { cfg.ShadowSunWidth = 3072; plugin.Save(); }
            if (ImGui.IsItemHovered()) ImGui.SetTooltip("恢复默认值 3072");
            Hint("太阳阴影图宽度（高度 = 宽度 × 5 级模块）。",
                "越大越：阴影越清晰但越吃显存 / 性能；越小越：越省性能。原值 2048（2048×10240），3072 → 3072×15360 约 2.25 倍精度。");

            ImGui.Spacing();
            ImGui.TextWrapped("状态：" + plugin.Shadows.Status);
            ImGui.TextDisabled($"钩子：{plugin.Shadows.HookStatus}｜重建 {plugin.Shadows.Remakes}｜请求 {plugin.Shadows.Requested}｜采纳 {plugin.Shadows.Honoured}");
            ImGui.TextDisabled("改动后要切一次画质或重进区域，游戏才会按新尺寸重建。");
        }

        // ── 界面与诊断 ──
        if (ImGui.CollapsingHeader("界面与诊断", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Check("屏幕状态牌", "hud", ref cfg.ShowHud, true,
                "是否显示左上角的实时状态牌。开 = 显示；关 = 隐藏（也可用 /lwlite hud 切换）。");

            if (ImGui.Button("写诊断报告（report.txt）##rep"))
                Plugin.Print("报告已写入：" + Report.Write(plugin));
            ImGui.SameLine();
            ImGui.TextDisabled("把游戏里的活数据一次性 dump 出来");
        }

        // ── 预设 ──
        DrawPresets(cfg);

        ImGui.Separator();
        if (ImGui.Button("保存设置")) plugin.Save();
        ImGui.SameLine();
        ImGui.TextDisabled("/lwlite status · sun on|off · shadow on|off · report");
    }

    // ── 预设 ─────────────────────────────────────────────────────────────

    private void DrawPresets(Configuration cfg)
    {
        ImGui.Separator();
        ImGui.TextDisabled("预设：把当前整套设置（太阳 / 阴天黄昏 / 阴影图 / HUD）存成一个名字，随时切回；可存多套。");

        ImGui.SetNextItemWidth(220);
        ImGui.InputText("##presetname", ref presetName, 64);
        ImGui.SameLine();
        if (ImGui.Button("保存为预设##presetsave"))
        {
            var n = (presetName ?? string.Empty).Trim();
            if (n.Length == 0)
            {
                Plugin.Print("先填预设名称再点保存");
            }
            else
            {
                cfg.Presets[n] = SunPreset.Capture(cfg);
                plugin.Save();
                selectedPreset = n;
                Plugin.Print($"预设「{n}」已保存（当前整套设置）");
            }
        }
        ImGui.SameLine();
        ImGui.TextDisabled("同名会覆盖");

        ImGui.SetNextItemWidth(220);
        if (ImGui.BeginCombo("##presetsel", string.IsNullOrEmpty(selectedPreset) ? "（选择预设）" : selectedPreset))
        {
            foreach (var kv in cfg.Presets)
            {
                if (ImGui.Selectable(kv.Key, kv.Key == selectedPreset))
                    selectedPreset = kv.Key;
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (ImGui.Button("应用预设##presetapply"))
        {
            if (cfg.Presets.TryGetValue(selectedPreset, out var p))
            {
                p.ApplyTo(cfg);
                plugin.Save();
                Plugin.Print($"已应用预设「{selectedPreset}」");
            }
            else Plugin.Print("先在下拉里选一个预设");
        }
        ImGui.SameLine();
        if (ImGui.Button("删除预设##presetdel"))
        {
            if (cfg.Presets.Remove(selectedPreset))
            {
                plugin.Save();
                Plugin.Print($"预设「{selectedPreset}」已删除");
                selectedPreset = "";
            }
            else Plugin.Print("先在下拉里选一个预设");
        }

        if (cfg.Presets.Count > 0)
        {
            var names = string.Join("、", cfg.Presets.Keys);
            ImGui.TextDisabled($"已存 {cfg.Presets.Count} 个：{names}");
        }
        else
        {
            ImGui.TextDisabled("还没有预设。");
        }
    }

    // ── 控件助手 ─────────────────────────────────────────────────────────

    /// <summary>参数说明：影响什么 + 越大越/越小越。</summary>
    private static void Hint(string effect, string dir)
    {
        ImGui.Indent(14);
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.60f, 0.63f, 0.68f, 1f));
        ImGui.TextWrapped("影响：" + effect);
        if (!string.IsNullOrEmpty(dir))
            ImGui.TextWrapped("　　" + dir);
        ImGui.PopStyleColor();
        ImGui.Unindent(14);
        ImGui.Spacing();
    }

    private void Check(string label, string id, ref bool v, bool def, string effect)
    {
        if (ImGui.Checkbox($"{label}##{id}", ref v)) plugin.Save();
        ImGui.SameLine();
        if (ImGui.SmallButton($"重置##r_{id}")) { v = def; plugin.Save(); }
        Hint(effect, string.Empty);
    }

    private void Sl(string label, string id, ref float v, float min, float max, string fmt, float def, string effect, string dir)
    {
        ImGui.SetNextItemWidth(300);
        if (ImGui.SliderFloat($"{label}##dv_{id}", ref v, min, max, fmt))
            plugin.Save();
        ImGui.SameLine();
        if (ImGui.SmallButton($"重置##r_{id}")) { v = def; plugin.Save(); }
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"恢复默认值 {def:0.####}（范围 {min:0.####} ~ {max:0.####}）");
        Hint(effect, dir);
    }
}
