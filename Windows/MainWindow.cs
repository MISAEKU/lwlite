using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LightwardenLite.Windows;

/// <summary>
/// lwlite 设置窗口：只保留真实太阳方向与阴影图尺寸两块。
/// 足部 IK 已独立为 Slk 插件（/slk 打开它的设置与调参窗口）。
/// </summary>
public sealed class MainWindow : Window
{
    private readonly Plugin plugin;

    public MainWindow(Plugin plugin)
        : base("lwlite###LWLiteMain", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        Size = new Vector2(660, 620);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var cfg = plugin.Config;

        ImGui.TextDisabled($"lwlite v{Plugin.VersionText} · 只写游戏自己的状态，不接管任何像素，不依赖 add-on");
        ImGui.TextDisabled("足部 IK 已独立为 Slk 插件（/slk 打开它的设置与调参窗口）。");
        ImGui.Separator();

        // ── 真实太阳方向 ──
        if (ImGui.CollapsingHeader("真实太阳方向（阴影跟着太阳走）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var on = cfg.EnableTrueSun;
            if (ImGui.Checkbox("启用##sun", ref on)) { cfg.EnableTrueSun = on; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("钩游戏的环境交接，改写光照方向");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("最低仰角 (°)##minel", ref cfg.SunMinElevation, 1f, 60f, "%.0f"))
                plugin.Save();
            ImGui.TextDisabled("游戏把太阳压得很高。抬高上限放低 → 斜阳下有长影子。15° 是原版默认。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("改写强度##amount", ref cfg.SunAmount, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("0 = 完全用游戏的光角，1 = 完全用天上太阳的位置。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("滑行时间常数 (s)##smooth", ref cfg.SunSmoothSeconds, 0f, 1.5f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("游戏按秒跳太阳，影子的方向也随之跳。0.35 秒让它缓慢挪过去；0 = 不滑行。");

            ImGui.Spacing();
            ImGui.TextDisabled("── 阴天与黄昏 ──");
            var ov = cfg.EnableOvercastLift;
            if (ImGui.Checkbox("阴天把光抬向天顶##ov", ref ov)) { cfg.EnableOvercastLift = ov; plugin.Save(); }
            ImGui.TextDisabled("云量查天气表，不学习、不用热身。抬起来之后阴天不再像聚光灯斜射，影子变短变软。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("阴天抬升强度##ovamt", ref cfg.OvercastLiftAmount, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("0 = 不抬，1 = 按云量抬满。0.6 大约是把「多云」抬到一半。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("抬升后离天顶至少 (°)##ovleast", ref cfg.OvercastLeastFromUp, 0f, 60f, "%.0f"))
                plugin.Save();
            ImGui.TextDisabled("完全垂直的光没有影子，那比不抬更假。8° 是原版的值。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("黄昏额外抬升##dusk", ref cfg.DuskLiftStrength, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("太阳越低越往天上收，能压掉低角度下的影子锯齿。注意：抬起来就等于放弃长影子，默认 0。");
            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("黄昏判定角度 (°)##duskband", ref cfg.DuskLiftBand, 1f, 60f, "%.0f"))
                plugin.Save();

            ImGui.Spacing();
            ImGui.TextWrapped("状态：" + plugin.Sun.Status);
            ImGui.TextDisabled($"钩子：{plugin.Sun.HookStatus}｜调用 {plugin.Sun.GetHookCalls()}｜指针匹配 {plugin.Sun.GetMatched()}｜改写 {plugin.Sun.GetWrites()}");
            ImGui.TextDisabled($"天气 {plugin.Sun.Weather}｜云量 {plugin.Sun.Cover:0.00}｜因抬升多抬 {plugin.Sun.LiftDegrees:0.#}°");
        }

        // ── 阴影图尺寸 ──
        if (ImGui.CollapsingHeader("太阳阴影图尺寸", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var sr = cfg.EnableShadowRes;
            if (ImGui.Checkbox("加大太阳阴影图##shadow", ref sr)) { cfg.EnableShadowRes = sr; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("改游戏初始化时的尺寸参数，不自己造纹理");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderInt("宽度##shadoww", ref cfg.ShadowSunWidth, 2048, 3264))
                plugin.Save();
            ImGui.TextDisabled("游戏原值 2048（×5 级模块 = 2048×10240）。3072 → 3072×15360，约 2.25 倍精度。");

            ImGui.Spacing();
            ImGui.TextWrapped("状态：" + plugin.Shadows.Status);
            ImGui.TextDisabled($"钩子：{plugin.Shadows.HookStatus}｜重建 {plugin.Shadows.Remakes}｜请求 {plugin.Shadows.Requested}｜采纳 {plugin.Shadows.Honoured}");
            ImGui.TextDisabled("改动后要切一次画质或重进区域，游戏才会按新尺寸重建。");
        }

        // ── 界面与诊断 ──
        if (ImGui.CollapsingHeader("界面与诊断", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var hud = cfg.ShowHud;
            if (ImGui.Checkbox("屏幕状态牌##hud", ref hud)) { cfg.ShowHud = hud; plugin.Save(); }

            if (ImGui.Button("写诊断报告（report.txt）##rep"))
                Plugin.Print("报告已写入：" + Report.Write(plugin));
            ImGui.SameLine();
            ImGui.TextDisabled("把游戏里的活数据一次性 dump 出来");
        }

        ImGui.Separator();
        if (ImGui.Button("保存设置")) plugin.Save();
        ImGui.SameLine();
        ImGui.TextDisabled("/lwlite status · sun on|off · shadow on|off · report");
    }
}
