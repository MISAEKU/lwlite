using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace Slk.Windows;

/// <summary>
/// Slk 设置窗口：足部 IK（从 lwlite 独立）+ 开发者实时调参 + 命名预设。
/// 每个参数都带：影响说明、越大越/越小越、单独「重置」回预设值。
/// </summary>
public sealed class MainWindow : Window
{
    private readonly Plugin plugin;
    private string presetName = "";
    private string selectedPreset = "";

    public MainWindow(Plugin plugin)
        : base("Slk###SlkMain", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        Size = new Vector2(800, 920);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var cfg = plugin.Config;
        cfg.Presets ??= new();

        ImGui.TextDisabled($"Slk v{Plugin.VersionText} · 足部 IK（从 lwlite 独立出来的腿部插件 · 开发版）");
        ImGui.TextDisabled("每个参数下都写了「影响 / 越大越 / 越小越」，旁边「重置」= 回到该参数的预设值。");
        ImGui.Separator();

        // ══ 足部 IK · 主设置 ══
        if (ImGui.CollapsingHeader("足部 IK · 主设置", ImGuiTreeNodeFlags.DefaultOpen))
        {
            Check("启用足部接地", "ik", ref cfg.EnableFootIk, true,
                "总开关。开 = 脚会找地面、踩台阶斜坡；关 = 脚完全回到游戏动画自己的位置。");

            Check("也管附近其他人 / NPC", "ikothers", ref cfg.FootIkOthers, true,
                "是否对附近其他玩家和 NPC 也做足部 IK。开 = 周围人也会踩实地面；关 = 只管自己，更省性能。");

            Check("走跑时也找地面", "ikwalk", ref cfg.FootIkWalk, true,
                "走跑过程中是否继续做脚落地修正。开 = 走路上下台阶脚也贴地；关 = 只在站定时接管（移动时脚完全由动画驱动）。");

            Check("表情动作里也接管", "ikemotes", ref cfg.FootIkEmotes, true,
                "表情动作 / 坐姿等非标准姿态里是否继续接管脚。开 = 动作里脚也找地；关 = 表情动作时松开 IK（避免把坐姿的脚拉直）。");

            Check("脚贴合斜坡", "ikroll", ref cfg.FootIkRoll, true,
                "脚掌是否按地面法线左右歪（侧倾）来贴合斜坡。开 = 侧坡上脚掌贴斜面；关 = 脚掌不侧倾。");

            Check("软膝（伸直时不锁死）", "iksoft", ref cfg.FootIkSoftKnee, true,
                "腿几乎伸直时的膝盖处理。开 = 接近伸直时逐渐软化、不锁成一根棍；关 = 硬解算到极限。");

            Sl("响应速度", "ikresp", ref cfg.FootIkResponse, 0.5f, 2.5f, "%.2f x", 1f,
                "所有 IK 弹簧 / 过渡时间的整体倍率（统一缩放内部的时间常数）。",
                "越大越跟手越硬、反应快但容易抖；越小越绵软越慢。1 = 原版数值。");

            Check("地面读数去离群（实验）", "ikfilter", ref cfg.FootIkRayFilter, false,
                "人没挪但射线读数突然大跳时，先沿用上一帧读数。开 = 读数更稳但台阶上会慢半拍；关 = 读数立即生效。");

            Check("下台阶时身体跟着沉（实验）", "ikseen", ref cfg.FootIkRootSeen, false,
                "用两只脚最低那块地面当根底下的第二意见，决定躯干要不要跟着沉。开 = 下台阶身体跟得更低；关 = 只用根射线判断。");

            Check("精确碰撞网格", "ikexact", ref cfg.FootIkExactMesh, true,
                "地面检测方式。开 = 直接读游戏 BGCollision 三角形拟合支撑平面（更准，失败回退射线）；关 = 只用竖直射线。");

            Check("精确踩台阶（Kinesis StairFoot + 双源融合）", "ikstairs", ref cfg.FootIkStairs, true,
                "两层地面判定互补，逐脚仲裁：" +
                "【旧层】缓存射线（去离群/水平预测/根兜底）+ 精确碰撞网格（脚底 4×3 足迹聚类平面拟合、滞回）→ 负责平地、斜坡、平台边缘、根地面，以及模型不可用时的兜底；" +
                "【新层】WorldGround 场景模型踏面 + StepState 台阶路径 + StairFoot 逐脚钉踏面/预测下一级 → 负责楼梯（碰撞是平滑斜坡，真踏面只在可视模型里）。" +
                "仲裁：模型与碰撞差超过 agree（平地 2 cm，上坡/上台阶 0）才用模型踏面；一端用模型另一端跟随；精确网格判定脚下无接触时否决模型踩实。" +
                "关 = 只用旧层（精确网格/射线），楼梯上会退回踩拟合斜坡。");

            Check("实时扫描预览", "ikscan", ref cfg.FootIkScanPreview, true,
                "游戏里是否画 9×9 地面网格与五条真实 IK 射线（蓝=低、绿=逻辑平面、橙=高）。开 = 可视化调试；关 = 不画。");

            Sl("裙子跟随", "ikskirt", ref cfg.FootIkSkirt, 0f, 1f, "%.2f", 0.7f,
                "裙骨跟随腿部修正的程度（二级裙骨再乘「裙摆二级骨比例」）。",
                "越大越：裙摆越跟着腿动、幅度越大；越小越：裙摆越少动、越接近原动画。");

            Sl("诊断放大", "ikboost", ref cfg.FootIkDebugBoost, 1f, 6f, "x%.1f", 1f,
                "把 IK 修正量乘上去显示，方便肉眼确认到底动没动（只用于诊断）。",
                "越大越：修正越夸张、越容易看见；1 = 真实修正量。诊断完请调回 1。");

            Sl("低点悬空脚吸脚时间", "iklowreach", ref cfg.FootIkLowReachTime, 0.05f, 1.5f, "%.2f s", 0.25f,
                "脚在低处悬空时被「吸」向地面的快慢（等价于 /slk lowreach）。",
                "越大越：吸得越慢越柔；越小越：吸得越快越硬。");

            ImGui.Spacing();
            ImGui.TextWrapped("漏斗：" + plugin.Feet.Funnel());
            ImGui.TextWrapped($"状态：{plugin.Feet.Status}");
            ImGui.TextDisabled($"钩子调用 {plugin.Feet.GetHookCalls()}｜角色 {plugin.Feet.Characters}｜" +
                               $"本帧修正 {plugin.Feet.Adjusting}｜最大抬起 {plugin.Feet.LargestLift:0.###} m｜" +
                               $"射线 {plugin.Feet.RaysLastFrame}");
            if (plugin.Feet.KeptOf > 0)
                ImGui.TextDisabled($"写回保持：{plugin.Feet.KeptOk}/{plugin.Feet.KeptOf}（低就说明姿势被动画覆盖了）");
            if (plugin.Feet.OffThread)
                ImGui.TextWrapped("注意：钩子在非主线程被调用过。");

            if (ImGui.Button("强制抬左腿 3 秒（测写回）##iktest"))
            {
                var lp = Plugin.ObjectTable.LocalPlayer;
                Plugin.Print(lp == null ? "先登入" : plugin.Feet.ForceTestAt(lp.Address));
            }
            ImGui.SameLine();
            ImGui.TextDisabled("绕开所有判定，直接走同一条写回路径");
        }

        // ══ 开发者实时调参 ══
        if (ImGui.CollapsingHeader("开发者实时调参（Slk · 拖动即生效）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var d = cfg.Dev ??= new DevTuning();
            ImGui.TextDisabled("默认值 = 0.9.0.0 写死常量；拖动后下一帧即生效并自动存盘。每行「重置」= 只把这个参数恢复默认。");
            if (ImGui.Button("恢复全部调参默认值##devreset"))
            {
                cfg.Dev = new DevTuning();
                plugin.Save();
                d = cfg.Dev;
                Plugin.Print("Slk 调参已恢复为 0.9.0.0 默认值");
            }
            ImGui.SameLine();
            ImGui.TextDisabled("只重置下面分组；不动上面的主开关与预设");

            if (ImGui.CollapsingHeader("IK · 响应 / 弹簧 / 残差限速##devGrpResp"))
            {
                Sl("权重建立时间 (s)", "WeightTime", ref d.WeightTime, 0.01f, 1f, "%.3f", 0.2f,
                    "IK 整体接管权重从 0 升到 1 的时间常数（脚开始被 IK 控制时的淡入）。",
                    "越大越：接管越慢越柔和、进入不突兀；越小越：一离地就立刻被接管、更跟手但可能突然。");
                Sl("站定落脚时间 (s)", "PlantTime", ref d.PlantTime, 0.02f, 1f, "%.3f", 0.15f,
                    "站定时落脚权重建立时间。",
                    "越大越：站定后脚踩实的过渡越慢越软；越小越：站定后脚很快贴地、更硬。");
                Sl("移动落脚时间 (s)", "PlantTimeMoving", ref d.PlantTimeMoving, 0.01f, 0.5f, "%.3f", 0.05f,
                    "移动时落脚权重建立时间。",
                    "越大越：走跑中落脚过渡越慢越软；越小越：移动中落脚更快更硬。");
                Sl("站定高度稳定 (s)", "LevelSettle", ref d.LevelSettle, 0.02f, 1f, "%.3f", 0.2f,
                    "站定时脚高度跟踪地面高度的弹簧稳定时间。",
                    "越大越：脚跟随高低起伏越慢越柔、滞后越明显；越小越：越紧贴地面、可能抖。");
                Sl("移动高度稳定 (s)", "LevelSettleMoving", ref d.LevelSettleMoving, 0.01f, 0.5f, "%.3f", 0.07f,
                    "移动时脚高度跟踪的弹簧稳定时间。",
                    "越大越：移动中对地面起伏反应越慢越柔；越小越：越紧跟地面、台阶上更容易抖。");
                Sl("高度突变阈值 (m)", "LevelJump", ref d.LevelJump, 0.002f, 0.2f, "%.3f", 0.02f,
                    "根地面高度一次变化超过此值，就当作整块地面在动（升降台等），不去追。",
                    "越大越：越容易忽略地面变化（升降台 / 大台阶不跟）；越小越：越敏感地跟着地面变。");
                Sl("脚掌俯仰稳定 (s)", "PitchSettle", ref d.PitchSettle, 0.02f, 1f, "%.3f", 0.15f,
                    "站定时脚掌俯仰（脚尖上下）弹簧的稳定时间。",
                    "越大越：脚掌贴斜坡的角度变化越慢越柔；越小越：越迅速贴合坡面、可能过冲。");
                Sl("移动俯仰稳定 (s)", "PitchSettleMoving", ref d.PitchSettleMoving, 0.01f, 0.5f, "%.3f", 0.08f,
                    "移动时脚掌俯仰弹簧的稳定时间。",
                    "越大越：走坡时脚掌角度变化越缓；越小越：越快贴合坡面。");
                Sl("躯干下沉稳定 (s)", "DropSettle", ref d.DropSettle, 0.02f, 1f, "%.3f", 0.2f,
                    "躯干（骨盆）下沉量的弹簧稳定时间。",
                    "越大越：身体下沉 / 回弹越慢越柔、延迟明显；越小越：下沉反应越快越硬、可能弹跳。");
                Sl("站→走速度下限", "StanceSlow", ref d.StanceSlow, 0f, 2f, "%.2f", 0.5f,
                    "站↔走过渡 SmoothStep 的速度下限（米/秒）。",
                    "越大越：更容易被判定为「在走」；越小越：更多低速动作仍按「站着」处理。");
                Sl("站→走速度上限", "StanceFast", ref d.StanceFast, 0.1f, 5f, "%.2f", 1.5f,
                    "站↔走过渡 SmoothStep 的速度上限（米/秒）。",
                    "越大越：要更快才算完全进入行走状态；越小越：稍一动就算在走。");
                Sl("脚速→刚性下限", "SpeedFastLo", ref d.SpeedFastLo, 0.05f, 3f, "%.2f", 0.5f,
                    "脚速→刚性的起始速度（米/秒）：fast = SmoothStep(下限, 上限, 脚速)。",
                    "越大越：脚速较快时才开始收紧高度跟踪；越小越：低速也更快切到刚性。");
                Sl("脚速→刚性上限", "SpeedFastHi", ref d.SpeedFastHi, 0.5f, 8f, "%.2f", 3.0f,
                    "脚速→刚性的上限速度（米/秒）。",
                    "越大越：需要更快脚速才达到最紧的跟踪（走起来更柔）；越小越：走起来更容易变硬。");
                Sl("脚踝修正弹簧 (s)", "AnkleSpring", ref d.AnkleSpring, 0.005f, 0.5f, "%.3f", 0.069f,
                    "脚踝修正的弹簧时间常数（ω = 4.74 / 此值）。",
                    "越大越：脚踝回正越慢越软、修正拖沓；越小越：越硬越跟手、可能抖。");
                Sl("残差限速·大腿 (rad/s)", "ResidualThigh", ref d.ResidualThigh, 0.5f, 30f, "%.1f", 8.6f,
                    "EaseCorrections：大腿 IK 残差每帧最大角速度。",
                    "越大越：大腿修正允许变化更快、跟得紧但可能瞬变；越小越：大腿动作越平滑但滞后。");
                Sl("残差限速·膝 (rad/s)", "ResidualKnee", ref d.ResidualKnee, 0.5f, 30f, "%.1f", 10.5f,
                    "EaseCorrections：膝 IK 残差每帧最大角速度。",
                    "越大越：膝修正越快越跟手；越小越：膝动作越平滑越慢。");
                Sl("残差限速·脚/裙 (rad/s)", "ResidualFoot", ref d.ResidualFoot, 0.5f, 30f, "%.1f", 7.5f,
                    "EaseCorrections：脚踝与裙骨 IK 残差每帧最大角速度。",
                    "越大越：脚踝 / 裙摆修正越快；越小越：越平滑越慢。");
                Sl("裙摆二级骨比例", "SkirtSecond", ref d.SkirtSecond, 0f, 1f, "%.2f", 0.5f,
                    "二级裙骨跟随比例（乘在「裙子跟随」主值上）。",
                    "越大越：第二层裙摆跟随腿部动作越多；越小越：二级裙摆越少动。");
            }

            if (ImGui.CollapsingHeader("IK · 上限 / 角度 / 门限##devGrpLimit"))
            {
                Sl("最大抬升 ×腿长", "MaxLiftFactor", ref d.MaxLiftFactor, 0f, 1.2f, "%.2f", 0.65f,
                    "脚最多能抬多高 = 此系数 × 腿长（MaxLift）。",
                    "越大越：能抬更高（高台阶 / 大落差跟得上，但可能把脚拉离地面）；越小越：抬升越保守。");
                Sl("最大下压 ×腿长", "MaxDropFactor", ref d.MaxDropFactor, 0f, 1f, "%.2f", 0.4f,
                    "躯干（骨盆）最多下沉多少 = 此系数 × 腿长（MaxDrop）。",
                    "越大越：下坡 / 低处身体能沉更多；越小越：沉得越少、更保守。");
                Sl("最大俯仰·射线 (°)", "MaxPitchDeg", ref d.MaxPitchDeg, 0f, 44f, "%.1f", 25f,
                    "射线模式下脚掌最大俯仰角（脚尖上翘 / 下压的极限）。",
                    "越大越：陡坡上脚掌允许更翘 / 更俯；越小越：脚掌越保持水平。");
                Sl("最大俯仰·精确网格 (°)", "MaxPitchExactDeg", ref d.MaxPitchExactDeg, 0f, 60f, "%.1f", 43f,
                    "精确碰撞网格模式下脚掌最大俯仰角。",
                    "越大越：陡坡脚掌贴合更明显；越小越：脚掌保持平。");
                Sl("最大侧倾 (°)", "MaxRollDeg", ref d.MaxRollDeg, 0f, 35f, "%.1f", 15f,
                    "脚掌贴合侧坡时左右歪的最大角度。",
                    "越大越：侧坡上脚掌更贴斜面；越小越：脚越平。");
                Sl("侧倾输入上限", "SideMax", ref d.SideMax, 0f, 1f, "%.3f", 0.5774f,
                    "地面法线侧向斜率的夹取上限（算侧倾前的输入限幅）。",
                    "越大越：允许用更陡的侧坡来算侧倾；越小越：侧倾输入被夹得越狠。");
                Sl("站立下沉门限 (m)", "StandGate", ref d.StandGate, 0f, 0.3f, "%.3f", 0.05f,
                    "站立时允许下沉的门限：maxRel - seenUnder > -此值 才允许下压。",
                    "越大越：更容易触发下沉（脚略高于地面也压身）；越小越：越谨慎、更少下沉。");
                Sl("移动下沉比例", "WalkDropShare", ref d.WalkDropShare, 0f, 1f, "%.2f", 0.4f,
                    "走动时下沉上限占 MaxDrop 的比例。",
                    "越大越：走路时身体也沉得多；越小越：走跑时几乎不沉身。");
                Sl("第二意见上限 (m)", "SeenUnderMax", ref d.SeenUnderMax, 0f, 1f, "%.2f", 0.25f,
                    "根地面 vs 双脚地面的最大修正量（开「下台阶跟沉」时生效）。",
                    "越大越：允许身体跟得更低更明显；越小越：修正越保守。");
                Sl("下压/抬升夹取倍率", "DropClampFactor", ref d.DropClampFactor, 0.5f, 3f, "%.2f", 1.5f,
                    "最终 shift 的夹取倍率：下限 = -MaxDrop × 此值、上限 = MaxLift × 此值。",
                    "越大越：允许的极限修正越大；越小越：夹得越紧越安全。");
                Sl("折叠余量下限 ×腿长", "FoldFloor", ref d.FoldFloor, 0f, 0.2f, "%.3f", 0.03f,
                    "完全屈膝前还保留的抬升余量下限（× 腿长）。",
                    "越大越：腿不会折到最弯、留更多余量；越小越：允许腿折得更紧（高台脚下踩得更深）。");
                Sl("站姿踝高门·下限", "UpGateLo", ref d.UpGateLo, 0f, 0.4f, "%.3f", 0.10f,
                    "站姿权重门 SmoothStep(下限, 上限, ±踝高比例) 的下限。",
                    "越大越：脚稍离地就减弱站姿接管（更早松手）；越小越：要抬更低才松手。");
                Sl("站姿踝高门·上限", "UpGateHi", ref d.UpGateHi, 0.05f, 0.6f, "%.3f", 0.18f,
                    "站姿权重门的踝高比例上限。",
                    "越大越：脚抬得更高才完全松手（接管范围更宽）；越小越：脚稍抬就完全松手。");
                Sl("摆腿抬起门·下限", "WalkUpLo", ref d.WalkUpLo, 0f, 0.8f, "%.3f", 0.25f,
                    "走动时按踝高 |Up| 减弱权重的下限。",
                    "越大越：摆腿时更早减弱 IK（抬脚更自然）；越小越：更低才减弱。");
                Sl("摆腿抬起门·上限", "WalkUpHi", ref d.WalkUpHi, 0.1f, 1f, "%.3f", 0.40f,
                    "走动时按踝高减弱权重的上限。",
                    "越大越：抬得更高才完全松手（摆腿时 IK 管得更多）；越小越：摆腿很快松手。");
            }

            if (ImGui.CollapsingHeader("IK · 地面检测 / 射线 / 写回##devGrpGround"))
            {
                Sl("站立/行走分界·下限", "StandSpeed", ref d.StandSpeed, 0f, 3f, "%.2f", 0.3f,
                    "速度低于此值按站立处理（米/秒）。",
                    "越大越：更多慢动作按站立处理（更稳）；越小越：更容易被判成行走。");
                Sl("站立/行走分界·上限", "WalkSpeed", ref d.WalkSpeed, 0.1f, 5f, "%.2f", 1.0f,
                    "速度高于此值按行走处理（米/秒）。",
                    "越大越：要跑起来才算行走；越小越：稍动就算行走。");
                Sl("射线起点抬高 (m)", "RayAbove", ref d.RayAbove, 0.2f, 3f, "%.2f", 0.9f,
                    "射线从根上方多高处开始往下打。",
                    "越大越：能探到更高处的平台 / 台阶；越小越：只探脚附近、更省射线。");
                Sl("根射线长度 (m)", "RayLength", ref d.RayLength, 0.3f, 6f, "%.2f", 1.6f,
                    "根平面射线的长度。",
                    "越大越：能探到更低处的地面（落差大时用）；越小越：探不到深落差。");
                Sl("脚射线长度 (m)", "FootRayLength", ref d.FootRayLength, 0.5f, 8f, "%.2f", 3.2f,
                    "脚跟 / 脚趾射线的长度。",
                    "越大越：能探到脚下更深的地面；越小越：探得越浅。");
                Sl("射线重打·水平 (m)", "RayRecheckDh", ref d.RayRecheckDh, 0.002f, 0.1f, "%.3f", 0.015f,
                    "脚水平移动超过此距离就重打射线。",
                    "越大越：重打越少越省、但地面变化跟得慢；越小越：越勤越准。");
                Sl("射线重打·垂直 (m)", "RayRecheckDy", ref d.RayRecheckDy, 0.002f, 0.1f, "%.3f", 0.01f,
                    "根高度变化超过此值就重打射线。",
                    "越大越：重打越少越省、对高度变化越迟钝；越小越：越勤越准。");
                Sl("射线缓存最大帧", "RayMaxAge", ref d.RayMaxAge, 1f, 120f, "%.0f", 30f,
                    "射线读数最多缓存多少帧就强制重打。",
                    "越大越：读数越旧（省性能但可能过期）；越小越：刷新越勤越准。");
                Sl("去离群阈值 (m)", "OutlierThreshold", ref d.OutlierThreshold, 0.05f, 1f, "%.2f", 0.25f,
                    "读数跳变超过此值先沿用上一帧（需开「地面读数去离群」）。",
                    "越大越：越少拦截、跳变更容易被采用；越小越：越容易把跳变当离群先沿用旧值。");
                Sl("去离群容忍帧", "OutlierMaxFrames", ref d.OutlierMaxFrames, 1f, 30f, "%.0f", 8f,
                    "连续这么多次都跳变就认账。",
                    "越大越：越顽固地沿用旧值、适应越慢；越小越：越快接受新读数。");
                Sl("腾空上升阈值 (m/帧)", "AirUp", ref d.AirUp, 0.005f, 0.2f, "%.3f", 0.025f,
                    "连续两帧上升超过此值就判定起跳 / 腾空并暂停 IK。",
                    "越大越：越不容易误判腾空（真跳了也可能不暂停）；越小越：稍微上升就暂停 IK。");
                Sl("落地回稳阈值 (m/帧)", "AirDown", ref d.AirDown, 0.002f, 0.2f, "%.3f", 0.015f,
                    "落地后高度变化小于此值算回稳、恢复 IK。",
                    "越大越：落地后更早恢复 IK；越小越：要更稳才恢复。");
                Sl("最小写入修正 (m)", "MinShift", ref d.MinShift, 0f, 0.03f, "%.3f", 0.002f,
                    "踝修正量小于此值就不写骨骼（防抖）。",
                    "越大越：小修正越被忽略、越少写；越小越：越敏感、微小修正也写。");
                Sl("最小写入俯仰 (rad)", "MinPitch", ref d.MinPitch, 0f, 0.03f, "%.3f", 0.002f,
                    "俯仰修正小于此值不写骨骼（防抖）。",
                    "越大越：小俯仰越被忽略、更稳；越小越：越敏感。");
                Sl("最小写入侧倾 (rad)", "MinSide", ref d.MinSide, 0f, 0.03f, "%.3f", 0.003f,
                    "侧倾修正小于此值不写骨骼（防抖）。",
                    "越大越：小侧倾越被忽略、更稳；越小越：越敏感。");
                Sl("其他角色上限 (个)", "MaxOthers", ref d.MaxOthers, 0f, 30f, "%.0f", 10f,
                    "附近最多接管多少个其他角色 / NPC。",
                    "越大越：管的人越多、越耗性能；越小越：越省。");
                Sl("其他角色范围 (m)", "OthersRange", ref d.OthersRange, 2f, 60f, "%.0f", 20f,
                    "搜索其他角色的半径。",
                    "越大越：范围越大、越耗性能；越小越：只管近处。");
                Sl("站姿判定·髋高比例", "StandingHip", ref d.StandingHip, 0.3f, 0.99f, "%.2f", 0.78f,
                    "表情动作里判断是否站立的髋高 / 腿长比例。",
                    "越大越：要求髋更接近直立高度才算站姿（判定更严）；越小越：更容易算站立。");
                Sl("站姿判定·踝高比例", "StandingAnkle", ref d.StandingAnkle, 0.01f, 0.4f, "%.2f", 0.12f,
                    "踝高偏差 / 腿长 超过此值即不算站立。",
                    "越大越：允许踝偏离更多（判定更宽松）；越小越：越严格。");
            }

            if (ImGui.CollapsingHeader("腿解算（LegIk）##devGrpLeg"))
            {
                Sl("软膝起始比例", "LegSoftFrom", ref d.LegSoftFrom, 0.90f, 0.999f, "%.3f", 0.975f,
                    "目标距离超过 腿长 × 此值 开始软化（不锁死膝）。",
                    "越大越：腿接近伸直就提前软化（膝盖更不容易锁直）；越小越：越晚软化。");
                Sl("可达上限比例", "LegMaxReach", ref d.LegMaxReach, 0.90f, 0.9999f, "%.4f", 0.9995f,
                    "目标距离超过 腿长 × 此值 被夹取。",
                    "越大越：允许腿伸得越直（够得更远）；越小越：伸得越保守。");
                Sl("最小可达余量", "LegMinReachMargin", ref d.LegMinReachMargin, 0f, 0.02f, "%.4f", 0.002f,
                    "最小可达距离 = |大腿-小腿| + 腿长 × 此值。",
                    "越大越：腿不会折到最紧、膝盖更难弯；越小越：允许折得更紧。");
                Sl("膝盖朝前偏置", "LegKneeForward", ref d.LegKneeForward, 0f, 0.6f, "%.2f", 0.15f,
                    "膝盖朝向的前向偏置（× 大腿长）。",
                    "越大越：膝盖越往前顶；越小越：膝盖越朝下、更自然。");
            }

            if (ImGui.CollapsingHeader("精确碰撞网格##devGrpMesh"))
            {
                Sl("网格收集半边长 (m)", "MeshHalf", ref d.MeshHalf, 0.8f, 3f, "%.2f", 1.5f,
                    "以角色为中心收集地面的水平半边长。",
                    "越大越：覆盖范围越全（高台 / 边缘更少回退射线）但更耗性能；越小越：越省、范围外回退射线。");
                Sl("最多三角形数", "MeshMaxTris", ref d.MeshMaxTris, 500f, 20000f, "%.0f", 9000f,
                    "碰撞网格最多收集多少三角形。",
                    "越大越：复杂地形覆盖越完整但越耗；越小越：越省、可能收集不全。");
                Sl("足迹半宽 (m)", "FootHalfWidth", ref d.FootHalfWidth, 0.01f, 0.12f, "%.3f", 0.045f,
                    "脚底 4×3 足迹的横向半宽。",
                    "越大越：足迹越宽、踩边缘时越早接触相邻平台；越小越：越窄越精确。");
                Sl("平台进入占比", "FootEnterShare", ref d.FootEnterShare, 0.1f, 0.9f, "%.2f", 0.40f,
                    "另一平台接触面积达到此占比才切换支撑平台。",
                    "越大越：越难切到新平台（滞回更强、更稳）；越小越：越容易切换（更灵敏）。");
                Sl("平台放弃占比", "FootReleaseShare", ref d.FootReleaseShare, 0.05f, 0.8f, "%.2f", 0.20f,
                    "当前平台接触面积低于此占比就放弃它。",
                    "越大越：越容易放弃当前平台（切换更快）；越小越：越黏住当前平台。");
                Sl("平台滞回帧数", "ExactHoldFrames", ref d.ExactHoldFrames, 1f, 30f, "%.0f", 6f,
                    "上次支撑面读数保鲜多少帧（平台滞回）。",
                    "越大越：越依赖旧平台（稳定但可能滞后）；越小越：越依赖当前帧读数。");
                Sl("平台匹配阈值 (m)", "ExactHoldMatch", ref d.ExactHoldMatch, 0.02f, 0.4f, "%.3f", 0.12f,
                    "新旧支撑面高度差在此范围内认作同一平台。",
                    "越大越：越容易把相近高度当同一平台（更稳）；越小越：越严格、更容易换平台。");
                Sl("平面外推上限 (m)", "PlaneClamp", ref d.PlaneClamp, 0.05f, 0.6f, "%.3f", 0.25f,
                    "支撑平面在踝 / 趾位置外推高度的最大值。",
                    "越大越：允许平面外推得更远；越小越：越不外推、越保守。");
                Sl("斜坡连接斜率", "SlopeJoinFactor", ref d.SlopeJoinFactor, 0f, 3f, "%.2f", 1.15f,
                    "斜坡上相邻采样允许高差 = 0.02 + 此值 × 间距。",
                    "越大越：斜坡越容易连成同一片（不易被拆碎）；越小越：越容易被拆开。");
                Sl("平面连接斜率", "FlatJoinFactor", ref d.FlatJoinFactor, 0f, 0.5f, "%.2f", 0.10f,
                    "平面上相邻采样允许高差 = 0.025 + 此值 × 间距。",
                    "越大越：平地上允许的起伏越大（更宽容）；越小越：越严格。");
                Sl("心跳自检间隔 (帧)", "ProbeIntervalFrames", ref d.ProbeIntervalFrames, 1f, 60f, "%.0f", 8f,
                    "原地不动也周期性强制重扫网格 / 重打射线的间隔。",
                    "越大越：越省但地形变化反应越慢；越小越：越勤越准越耗。");
                Sl("网格刷新·移动帧", "MeshMoveFrames", ref d.MeshMoveFrames, 1f, 30f, "%.0f", 4f,
                    "移动 / 高度变化时网格刷新间隔（帧）。",
                    "越大越：越省但移动时地面跟得越慢；越小越：越勤。");
                Sl("网格刷新·静止帧", "MeshIdleFrames", ref d.MeshIdleFrames, 4f, 180f, "%.0f", 30f,
                    "原地静止时网格刷新间隔（帧）。",
                    "越大越：越省；越小越：越勤越耗。");
                Sl("强制刷新·水平 (m)", "MeshMoveDist", ref d.MeshMoveDist, 0.05f, 1f, "%.2f", 0.30f,
                    "水平移动超过此距离立刻重扫网格。",
                    "越大越：越少立刻重扫（更省，但变化跟得慢）；越小越：越敏感。");
                Sl("强制刷新·高度 (m)", "MeshHeightDist", ref d.MeshHeightDist, 0.05f, 1f, "%.2f", 0.20f,
                    "高度变化超过此值立刻重扫网格。",
                    "越大越：越不敏感、越省；越小越：越敏感。");
                Sl("微位移阈值 (m)", "MeshTinyMove", ref d.MeshTinyMove, 0.005f, 0.2f, "%.3f", 0.03f,
                    "超过此小位移才按「移动中」的节奏刷新网格。",
                    "越大越：小碎步也按静止节奏刷（更省）；越小越：小动也勤刷。");
                Sl("微高度阈值 (m)", "MeshTinyHeight", ref d.MeshTinyHeight, 0.005f, 0.2f, "%.3f", 0.03f,
                    "超过此小高度变化才按「移动中」的节奏刷新网格。",
                    "越大越：小起伏也按静止节奏刷（更省）；越小越：小动也勤刷。");
                Sl("失败冷却帧", "MeshFailCooldown", ref d.MeshFailCooldown, 0f, 120f, "%.0f", 15f,
                    "网格收集失败后等多少帧再试。",
                    "越大越：失败后越久不重试（更省）；越小越：越早重试。");
            }

            if (ImGui.CollapsingHeader("精确踩台阶（Kinesis StepState / StairFoot）##devGrpStairs"))
            {
                Check("用场景模型取真实踏面（Kinesis WorldGround）", "StairModels", ref d.StairModels, true,
                    "踩台阶的地面从哪来。开 = 除了碰撞射线，还读角色周围 BgPart / 地形 plate 的可视模型网格，取该点最高的可站立表面当踏面" +
                    "（Kinesis 的做法：楼梯碰撞是平滑斜坡，真正一级一级的踏面只在模型里；模型高度与碰撞差超过阈值就以模型为准）。" +
                    "关 = 只用碰撞射线（楼梯会被当成一条连续斜坡，StepState 直接判定不是楼梯段）。" +
                    "开：脚踩在看得见的踏面/立面上，才可能钉踏面、预测下一级；关：退回踩假斜坡。");
                Sl("路径·最大单帧台阶 (m)", "StairMaxStep", ref d.StairMaxStep, 0.2f, 1.5f, "%.2f", 0.75f,
                    "台阶路径（StepState）允许的最大单帧高度变化与偏移上限；超过就当作传送/跳跃重置路径。",
                    "越大越：能容忍更陡的台阶跳变、偏移上限更高；越小越：稍大跳变就重置，更保守。");
                Sl("路径·弹簧稳定时间 (s)", "StairSettle", ref d.StairSettle, 0.05f, 1f, "%.3f", 0.25f,
                    "台阶路径垂直偏移弹簧的稳定时间（ω = 4.74 / 此值）。",
                    "越大越：爬升越柔越拖、台阶感越弱；越小越：越紧跟台阶跳变、越硬。");
                Sl("路径·剖面重扫间隔 (s)", "StairScanInterval", ref d.StairScanInterval, 0.02f, 0.5f, "%.3f", 0.105f,
                    "移动中多久重扫一次前方 8 点剖面（判断是不是连续台阶）。",
                    "越大越：重扫越少越省、反应略慢；越小越：越勤越准但射线更多。");
                Sl("踩实判定·脚垫上限 (m)", "StairPinPad", ref d.StairPinPad, 0.002f, 0.08f, "%.3f", 0.021f,
                    "脚垫高度低于此值才认为脚已踩实、允许把脚钉在踏面上（pinned）。",
                    "越大越：脚稍微悬空也会被钉住（更粘地、可能吸脚）；越小越：只有真正贴地才钉。");
                Sl("摆动判定·脚垫下限 (m)", "StairSwingPad", ref d.StairSwingPad, 0f, 0.04f, "%.3f", 0.012f,
                    "脚垫高度高于此值才进入「抬脚/预测下一级踏面」分支。",
                    "越大越：脚抬得更高才开始预测（更晚）；越小越：稍微离地就当作摆动、提前预测。");
                Sl("抬脚复位·脚垫阈值 (m)", "StairLiftPad", ref d.StairLiftPad, 0.01f, 0.2f, "%.3f", 0.046f,
                    "脚垫高过此值视为已经离地：解除钉住、重置本次摆动的踏面预测。",
                    "越大越：抬得很高才认为离地（预测保留更久）；越小越：轻轻一抬就重置预测。");
                Sl("grounded·淡出起点 (m)", "StairGroundLo", ref d.StairGroundLo, 0.002f, 0.2f, "%.3f", 0.028f,
                    "两只脚里较低那只脚的脚垫高过此值，开始按比例收回落脚修正（起跳/腾空过渡）。",
                    "越大越：脚一离地就更快松开 IK；越小越：离地后仍保持接地修正更久。");
                Sl("grounded·淡出终点 (m)", "StairGroundHi", ref d.StairGroundHi, 0.01f, 0.4f, "%.3f", 0.105f,
                    "脚垫高过此值完全视为腾空，落脚修正与俯仰全部归零。",
                    "越大越：腾空判定更晚、跑动时更常保留修正；越小越：稍离地就完全放开。");
                Sl("钉住·水平牵引上限 (m)", "StairAnchorLimit", ref d.StairAnchorLimit, 0f, 0.2f, "%.3f", 0.042f,
                    "脚被钉在踏面上时，最多允许把脚踝往世界锚点水平拉回多少（再乘体型）。",
                    "越大越：脚被拉得更死、滑动更少但步态更僵；越小越：更顺动画、脚在踏面上可能滑。");
                Sl("骨盆下沉·稳定时间 (s)", "StairPelvisTime", ref d.StairPelvisTime, 0.03f, 1f, "%.3f", 0.17f,
                    "爬坡（台阶飞越权重）时骨盆微沉的弹簧稳定时间。",
                    "越大越：下沉越慢越柔；越小越：越紧跟坡度变化。");
                Sl("骨盆下沉·系数 ×腿长", "StairPelvisClear", ref d.StairPelvisClear, 0f, 0.15f, "%.3f", 0.034f,
                    "爬坡时骨盆额外下沉量 = 此系数 × 腿长 × min(|坡度|×2, 1)，给膝盖留净空。",
                    "越大越：上台阶时身体压得更低、膝盖更弯；越小越：越接近不压。0 = 关闭。");
                Sl("步态·走路周期 (s)", "StairWalkPeriod", ref d.StairWalkPeriod, 0.4f, 2f, "%.3f", 1.0667f,
                    "走路步态周期的缺省值（同一只脚两次落地的间隔），还没量到真实落地节奏时用它。",
                    "越大越：按更慢的步频预测抬脚时机；越小越：按更快的步频预测。");
                Sl("步态·跑步周期 (s)", "StairRunPeriod", ref d.StairRunPeriod, 0.25f, 1.5f, "%.3f", 0.6667f,
                    "跑步步态周期的缺省值（速度 > 3.2 m/s 时用）。",
                    "越大越：按更慢的步频预测；越小越：按更快的步频预测。");
            }
        }

        // ══ 预设 ══
        DrawPresets(cfg);

        ImGui.Separator();
        if (ImGui.Button("保存设置")) plugin.Save();
        ImGui.SameLine();
        ImGui.TextDisabled("/slk status · on|off · exact on|off · scan on|off · lift · lowreach · test");
    }

    // ── 预设 ─────────────────────────────────────────────────────────────

    private void DrawPresets(Configuration cfg)
    {
        ImGui.Separator();
        ImGui.TextDisabled("预设：把当前整套设置（主开关 + 全部调参）存成一个名字，随时切回；可存多套。");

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
                cfg.Presets[n] = SlkPreset.Capture(cfg);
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

    /// <summary>开发版调参滑块：直接绑到 cfg.Dev 字段，抬手即写盘，下一帧生效；带单参数重置。</summary>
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
