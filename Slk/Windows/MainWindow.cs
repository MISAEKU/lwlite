using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace Slk.Windows;

/// <summary>
/// Slk 设置窗口：足部 IK（从 lwlite 独立）+ 开发者实时调参。
/// </summary>
public sealed class MainWindow : Window
{
    private readonly Plugin plugin;

    public MainWindow(Plugin plugin)
        : base("Slk###SlkMain", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        Size = new Vector2(660, 780);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var cfg = plugin.Config;

        ImGui.TextDisabled($"Slk v{Plugin.VersionText} · 足部 IK（从 lwlite 独立出来的腿部插件 · 开发版）");
        ImGui.Separator();

        // ── 足部 IK ──
        if (ImGui.CollapsingHeader("足部 IK", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var ik = cfg.EnableFootIk;
            if (ImGui.Checkbox("启用足部接地##ik", ref ik)) { cfg.EnableFootIk = ik; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("本地姿势批量写回 + 骨盆姿势内下沉 + 残差限速");

            var others = cfg.FootIkOthers;
            if (ImGui.Checkbox("也管附近其他人 / NPC##ikothers", ref others)) { cfg.FootIkOthers = others; plugin.Save(); }

            var walk = cfg.FootIkWalk;
            if (ImGui.Checkbox("走跑时也找地面##ikwalk", ref walk)) { cfg.FootIkWalk = walk; plugin.Save(); }

            var emotes = cfg.FootIkEmotes;
            if (ImGui.Checkbox("表情动作里也接管##ikemotes", ref emotes)) { cfg.FootIkEmotes = emotes; plugin.Save(); }

            var roll = cfg.FootIkRoll;
            if (ImGui.Checkbox("脚贴合斜坡##ikroll", ref roll)) { cfg.FootIkRoll = roll; plugin.Save(); }

            var soft = cfg.FootIkSoftKnee;
            if (ImGui.Checkbox("软膝（伸直时不锁死）##iksoft", ref soft)) { cfg.FootIkSoftKnee = soft; plugin.Save(); }

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("响应速度##ikresp", ref cfg.FootIkResponse, 0.5f, 2.5f, "%.2f x"))
                plugin.Save();
            ImGui.TextDisabled("1 = 原版数值。往右更跟手（硬），往左更绵软。");

            var filter = cfg.FootIkRayFilter;
            if (ImGui.Checkbox("地面读数去离群（实验）##ikfilter", ref filter)) { cfg.FootIkRayFilter = filter; plugin.Save(); }
            ImGui.TextDisabled("人没挪、读数却突然跳很多时先沿用上一帧。默认关：它会让台阶上的读数慢半拍。");

            var seen = cfg.FootIkRootSeen;
            if (ImGui.Checkbox("下台阶时身体跟着沉（实验）##ikseen", ref seen)) { cfg.FootIkRootSeen = seen; plugin.Save(); }
            ImGui.TextDisabled("用两只脚最低的那块地面当根底下的第二意见。默认关：会改动落脚判定的输入，先确认基础手感。");

            var scan = cfg.FootIkScanPreview;
            if (ImGui.Checkbox("实时扫描预览（地形网格 + 射线）##ikscan", ref scan)) { cfg.FootIkScanPreview = scan; plugin.Save(); }
            ImGui.TextDisabled("游戏内画 9×9 地面网格与五条真实 IK 射线；蓝=低、绿=逻辑平面、橙=高。也可用 /slk scan on|off。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("裙子跟随##ikskirt", ref cfg.FootIkSkirt, 0f, 1f, "%.2f"))
                plugin.Save();

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("诊断放大##boost", ref cfg.FootIkDebugBoost, 1f, 6f, "x%.1f"))
                plugin.Save();
            ImGui.TextDisabled("把修正量乘上去，好一眼看见到底动没动。诊断完调回 1。");

            if (ImGui.Button("强制抬左腿 3 秒（测写回）##iktest"))
            {
                var lp = Plugin.ObjectTable.LocalPlayer;
                Plugin.Print(lp == null ? "先登入" : plugin.Feet.ForceTestAt(lp.Address));
            }
            ImGui.SameLine();
            ImGui.TextDisabled("绕开所有判定，直接走同一条写回路径");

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
        }

        // ── 开发者实时调参（Slk） ──
        if (ImGui.CollapsingHeader("开发者实时调参（Slk · 拖动即生效）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var d = cfg.Dev ??= new DevTuning();
            ImGui.TextDisabled("默认值 = 0.9.0.0 写死常量；拖动后下一帧即生效并自动存盘。鼠标悬停看说明与默认值。");
            if (ImGui.Button("恢复全部调参默认值##devreset"))
            {
                cfg.Dev = new DevTuning();
                plugin.Save();
                d = cfg.Dev;
                Plugin.Print("Slk 调参已恢复为 0.9.0.0 默认值");
            }
            ImGui.SameLine();
            ImGui.TextDisabled("只重置下面分组；不动上面的主开关");

            if (ImGui.CollapsingHeader("IK · 响应 / 弹簧 / 残差限速##devGrpResp"))
            {
                Sl("权重建立时间 (s)", "WeightTime", ref d.WeightTime, 0.01f, 1f, "%.3f", 0.2f, "FootPlan.W：整体接管权重 0→1 的时间常数");
                Sl("站定落脚时间 (s)", "PlantTime", ref d.PlantTime, 0.02f, 1f, "%.3f", 0.15f, "站定时落脚权重建立时间");
                Sl("移动落脚时间 (s)", "PlantTimeMoving", ref d.PlantTimeMoving, 0.01f, 0.5f, "%.3f", 0.05f, "移动时落脚权重建立时间");
                Sl("站定高度稳定 (s)", "LevelSettle", ref d.LevelSettle, 0.02f, 1f, "%.3f", 0.2f, "站定时脚高度跟踪弹簧稳定时间");
                Sl("移动高度稳定 (s)", "LevelSettleMoving", ref d.LevelSettleMoving, 0.01f, 0.5f, "%.3f", 0.07f, "移动时高度跟踪稳定时间");
                Sl("高度突变阈值 (m)", "LevelJump", ref d.LevelJump, 0.002f, 0.2f, "%.3f", 0.02f, "根地面变化超过此值当作整块地在动，不追");
                Sl("脚掌俯仰稳定 (s)", "PitchSettle", ref d.PitchSettle, 0.02f, 1f, "%.3f", 0.15f, "脚掌俯仰弹簧稳定时间");
                Sl("移动俯仰稳定 (s)", "PitchSettleMoving", ref d.PitchSettleMoving, 0.01f, 0.5f, "%.3f", 0.08f, "移动时俯仰弹簧稳定时间");
                Sl("躯干下沉稳定 (s)", "DropSettle", ref d.DropSettle, 0.02f, 1f, "%.3f", 0.2f, "躯干下压弹簧稳定时间");
                Sl("站→走速度下限", "StanceSlow", ref d.StanceSlow, 0f, 2f, "%.2f", 0.5f, "站/走过渡 SmoothStep 速度下限（米/秒）");
                Sl("站→走速度上限", "StanceFast", ref d.StanceFast, 0.1f, 5f, "%.2f", 1.5f, "站/走过渡 SmoothStep 速度上限（米/秒）");
                Sl("脚速→刚性下限", "SpeedFastLo", ref d.SpeedFastLo, 0.05f, 3f, "%.2f", 0.5f, "移动高度稳定里 fast = SmoothStep(此值, 上限, 脚速)");
                Sl("脚速→刚性上限", "SpeedFastHi", ref d.SpeedFastHi, 0.5f, 8f, "%.2f", 3.0f, "移动高度稳定里 fast 的速度上限");
                Sl("脚踝修正弹簧 (s)", "AnkleSpring", ref d.AnkleSpring, 0.005f, 0.5f, "%.3f", 0.069f, "踝修正弹簧时间常数（ω = 4.74 / 此值）；越小越硬越跟手");
                Sl("残差限速·大腿 (rad/s)", "ResidualThigh", ref d.ResidualThigh, 0.5f, 30f, "%.1f", 8.6f, "EaseCorrections：大腿 IK 残差每帧最大角速度");
                Sl("残差限速·膝 (rad/s)", "ResidualKnee", ref d.ResidualKnee, 0.5f, 30f, "%.1f", 10.5f, "EaseCorrections：膝 IK 残差最大角速度");
                Sl("残差限速·脚/裙 (rad/s)", "ResidualFoot", ref d.ResidualFoot, 0.5f, 30f, "%.1f", 7.5f, "EaseCorrections：脚踝与裙骨 IK 残差最大角速度");
                Sl("裙摆二级骨比例", "SkirtSecond", ref d.SkirtSecond, 0f, 1f, "%.2f", 0.5f, "二级裙骨跟随 = 「裙子跟随」主值 × 此值");
            }

            if (ImGui.CollapsingHeader("IK · 上限 / 角度 / 门限##devGrpLimit"))
            {
                Sl("最大抬升 ×腿长", "MaxLiftFactor", ref d.MaxLiftFactor, 0f, 1.2f, "%.2f", 0.65f, "MaxLift = 此系数 × 腿长");
                Sl("最大下压 ×腿长", "MaxDropFactor", ref d.MaxDropFactor, 0f, 1f, "%.2f", 0.4f, "MaxDrop = 此系数 × 腿长");
                Sl("最大俯仰·射线 (°)", "MaxPitchDeg", ref d.MaxPitchDeg, 0f, 44f, "%.1f", 25f, "回退射线模式脚掌最大俯仰角");
                Sl("最大俯仰·精确网格 (°)", "MaxPitchExactDeg", ref d.MaxPitchExactDeg, 0f, 60f, "%.1f", 43f, "精确碰撞网格模式脚掌最大俯仰角");
                Sl("最大侧倾 (°)", "MaxRollDeg", ref d.MaxRollDeg, 0f, 35f, "%.1f", 15f, "脚掌贴合斜坡的最大侧倾（用 tan 夹取）");
                Sl("侧倾输入上限", "SideMax", ref d.SideMax, 0f, 1f, "%.3f", 0.5774f, "地面法线侧向斜率的夹取上限");
                Sl("站立下沉门限 (m)", "StandGate", ref d.StandGate, 0f, 0.3f, "%.3f", 0.05f, "普通模式下 maxRel - seenUnder > -此值 才允许下压");
                Sl("移动下沉比例", "WalkDropShare", ref d.WalkDropShare, 0f, 1f, "%.2f", 0.4f, "走动时下压上限 = MaxDrop × 此值");
                Sl("第二意见上限 (m)", "SeenUnderMax", ref d.SeenUnderMax, 0f, 1f, "%.2f", 0.25f, "根地面 vs 双脚地面的最大修正量（开『下台阶跟沉』时生效）");
                Sl("下压/抬升夹取倍率", "DropClampFactor", ref d.DropClampFactor, 0.5f, 3f, "%.2f", 1.5f, "shift 夹取下限 = -MaxDrop × 此值；原版 1.5");
                Sl("折叠余量下限 ×腿长", "FoldFloor", ref d.FoldFloor, 0f, 0.2f, "%.3f", 0.03f, "完全屈膝前还剩的抬升余量下限");
                Sl("站姿踝高门·下限", "UpGateLo", ref d.UpGateLo, 0f, 0.4f, "%.3f", 0.10f, "站姿权重门 SmoothStep(下限, 上限, ±踝高比例)");
                Sl("站姿踝高门·上限", "UpGateHi", ref d.UpGateHi, 0.05f, 0.6f, "%.3f", 0.18f, "站姿权重门的踝高比例上限");
                Sl("摆腿抬起门·下限", "WalkUpLo", ref d.WalkUpLo, 0f, 0.8f, "%.3f", 0.25f, "走动时按踝高减弱权重的下限");
                Sl("摆腿抬起门·上限", "WalkUpHi", ref d.WalkUpHi, 0.1f, 1f, "%.3f", 0.40f, "走动时按踝高减弱权重的上限");
            }

            if (ImGui.CollapsingHeader("IK · 地面检测 / 射线 / 写回##devGrpGround"))
            {
                Sl("站立/行走分界·下限", "StandSpeed", ref d.StandSpeed, 0f, 3f, "%.2f", 0.3f, "速度低于此值按站立处理（米/秒）");
                Sl("站立/行走分界·上限", "WalkSpeed", ref d.WalkSpeed, 0.1f, 5f, "%.2f", 1.0f, "速度高于此值按行走处理（米/秒）");
                Sl("射线起点抬高 (m)", "RayAbove", ref d.RayAbove, 0.2f, 3f, "%.2f", 0.9f, "射线从根上方多高开始往下打");
                Sl("根射线长度 (m)", "RayLength", ref d.RayLength, 0.3f, 6f, "%.2f", 1.6f, "根平面射线的长度");
                Sl("脚射线长度 (m)", "FootRayLength", ref d.FootRayLength, 0.5f, 8f, "%.2f", 3.2f, "脚跟/脚趾射线的长度");
                Sl("射线重打·水平 (m)", "RayRecheckDh", ref d.RayRecheckDh, 0.002f, 0.1f, "%.3f", 0.015f, "脚移动超过此水平距离就重打射线");
                Sl("射线重打·垂直 (m)", "RayRecheckDy", ref d.RayRecheckDy, 0.002f, 0.1f, "%.3f", 0.01f, "根高度变化超过此值就重打射线");
                Sl("射线缓存最大帧", "RayMaxAge", ref d.RayMaxAge, 1f, 120f, "%.0f", 30f, "射线读数最多缓存多少帧就强制重打");
                Sl("去离群阈值 (m)", "OutlierThreshold", ref d.OutlierThreshold, 0.05f, 1f, "%.2f", 0.25f, "读数跳变超过此值先沿用上一帧（需开『地面读数去离群』）");
                Sl("去离群容忍帧", "OutlierMaxFrames", ref d.OutlierMaxFrames, 1f, 30f, "%.0f", 8f, "连续这么多次都跳变就认账");
                Sl("腾空上升阈值 (m/帧)", "AirUp", ref d.AirUp, 0.005f, 0.2f, "%.3f", 0.025f, "连续两帧上升超过此值判定起跳/腾空");
                Sl("落地回稳阈值 (m/帧)", "AirDown", ref d.AirDown, 0.002f, 0.2f, "%.3f", 0.015f, "落地后高度变化小于此值算回稳");
                Sl("最小写入修正 (m)", "MinShift", ref d.MinShift, 0f, 0.03f, "%.3f", 0.002f, "踝修正小于此值不写骨骼");
                Sl("最小写入俯仰 (rad)", "MinPitch", ref d.MinPitch, 0f, 0.03f, "%.3f", 0.002f, "俯仰修正小于此值不写骨骼");
                Sl("最小写入侧倾 (rad)", "MinSide", ref d.MinSide, 0f, 0.03f, "%.3f", 0.003f, "侧倾修正小于此值不写骨骼");
                Sl("其他角色上限 (个)", "MaxOthers", ref d.MaxOthers, 0f, 30f, "%.0f", 10f, "附近最多接管多少个其他角色/NPC");
                Sl("其他角色范围 (m)", "OthersRange", ref d.OthersRange, 2f, 60f, "%.0f", 20f, "搜索其他角色的半径");
                Sl("站姿判定·髋高比例", "StandingHip", ref d.StandingHip, 0.3f, 0.99f, "%.2f", 0.78f, "表情动作里判断是否站立的髋高 / 腿长");
                Sl("站姿判定·踝高比例", "StandingAnkle", ref d.StandingAnkle, 0.01f, 0.4f, "%.2f", 0.12f, "踝高偏差 / 腿长 超过即不算站立");
            }

            if (ImGui.CollapsingHeader("腿解算（LegIk）##devGrpLeg"))
            {
                Sl("软膝起始比例", "LegSoftFrom", ref d.LegSoftFrom, 0.90f, 0.999f, "%.3f", 0.975f, "目标距离超过 腿长×此值 开始软化（不锁死膝）");
                Sl("可达上限比例", "LegMaxReach", ref d.LegMaxReach, 0.90f, 0.9999f, "%.4f", 0.9995f, "目标超过 腿长×此值 被夹取");
                Sl("最小可达余量", "LegMinReachMargin", ref d.LegMinReachMargin, 0f, 0.02f, "%.4f", 0.002f, "最小可达距离 = |大腿-小腿| + 腿长×此值");
                Sl("膝盖朝前偏置", "LegKneeForward", ref d.LegKneeForward, 0f, 0.6f, "%.2f", 0.15f, "膝盖朝向的前向偏置（× 大腿长）；越大膝盖越朝前顶");
            }

            if (ImGui.CollapsingHeader("精确碰撞网格##devGrpMesh"))
            {
                Sl("网格收集半边长 (m)", "MeshHalf", ref d.MeshHalf, 0.8f, 3f, "%.2f", 1.5f, "以角色为中心收集地面的水平半边长");
                Sl("最多三角形数", "MeshMaxTris", ref d.MeshMaxTris, 500f, 20000f, "%.0f", 9000f, "碰撞网格最多收集多少三角形");
                Sl("足迹半宽 (m)", "FootHalfWidth", ref d.FootHalfWidth, 0.01f, 0.12f, "%.3f", 0.045f, "脚底 4×3 足迹的横向半宽");
                Sl("平台进入占比", "FootEnterShare", ref d.FootEnterShare, 0.1f, 0.9f, "%.2f", 0.40f, "另一平台接触面积达到此占比才切换支撑平台");
                Sl("平台放弃占比", "FootReleaseShare", ref d.FootReleaseShare, 0.05f, 0.8f, "%.2f", 0.20f, "当前平台接触面积低于此占比就放弃");
                Sl("平台滞回帧数", "ExactHoldFrames", ref d.ExactHoldFrames, 1f, 30f, "%.0f", 6f, "上次支撑面读数保鲜多少帧（平台滞回）");
                Sl("平台匹配阈值 (m)", "ExactHoldMatch", ref d.ExactHoldMatch, 0.02f, 0.4f, "%.3f", 0.12f, "新旧支撑面高度差在此范围内认作同一平台");
                Sl("平面外推上限 (m)", "PlaneClamp", ref d.PlaneClamp, 0.05f, 0.6f, "%.3f", 0.25f, "支撑平面在踝/趾位置外推高度的最大值");
                Sl("斜坡连接斜率", "SlopeJoinFactor", ref d.SlopeJoinFactor, 0f, 3f, "%.2f", 1.15f, "斜坡上相邻采样允许高差 = 0.02 + 此值×间距");
                Sl("平面连接斜率", "FlatJoinFactor", ref d.FlatJoinFactor, 0f, 0.5f, "%.2f", 0.10f, "平面上相邻采样允许高差 = 0.025 + 此值×间距");
                Sl("心跳自检间隔 (帧)", "ProbeIntervalFrames", ref d.ProbeIntervalFrames, 1f, 60f, "%.0f", 8f, "原地不动也周期性强制重扫网格/重打射线的间隔");
                Sl("网格刷新·移动帧", "MeshMoveFrames", ref d.MeshMoveFrames, 1f, 30f, "%.0f", 4f, "移动/高度变化时的网格刷新间隔（帧）");
                Sl("网格刷新·静止帧", "MeshIdleFrames", ref d.MeshIdleFrames, 4f, 180f, "%.0f", 30f, "原地静止时的网格刷新间隔（帧）");
                Sl("强制刷新·水平 (m)", "MeshMoveDist", ref d.MeshMoveDist, 0.05f, 1f, "%.2f", 0.30f, "水平移动超过此距离立刻重扫网格");
                Sl("强制刷新·高度 (m)", "MeshHeightDist", ref d.MeshHeightDist, 0.05f, 1f, "%.2f", 0.20f, "高度变化超过此值立刻重扫网格");
                Sl("微位移阈值 (m)", "MeshTinyMove", ref d.MeshTinyMove, 0.005f, 0.2f, "%.3f", 0.03f, "超过此小位移才按『移动中』的节奏刷新网格");
                Sl("微高度阈值 (m)", "MeshTinyHeight", ref d.MeshTinyHeight, 0.005f, 0.2f, "%.3f", 0.03f, "超过此小高度变化才按『移动中』的节奏刷新网格");
                Sl("失败冷却帧", "MeshFailCooldown", ref d.MeshFailCooldown, 0f, 120f, "%.0f", 15f, "网格收集失败后等多少帧再试");
            }

        }

        // ── 界面与诊断 ──
        if (ImGui.CollapsingHeader("界面与诊断", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var hud = cfg.ShowHud;
            if (ImGui.Checkbox("屏幕状态牌##hud", ref hud)) { cfg.ShowHud = hud; plugin.Save(); }

        }

        ImGui.Separator();
        if (ImGui.Button("保存设置")) plugin.Save();
        ImGui.SameLine();
        ImGui.TextDisabled("/slk status · on|off · exact on|off · scan on|off · lift · lowreach · test");
    }

    /// <summary>开发版调参滑块：直接绑到 cfg.Dev 字段，抬手即写盘，下一帧生效。</summary>
    private void Sl(string label, string id, ref float v, float min, float max, string fmt, float def, string tip)
    {
        ImGui.SetNextItemWidth(280);
        if (ImGui.SliderFloat($"{label}##dv_{id}", ref v, min, max, fmt))
            plugin.Save();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{tip}\n默认 {def:0.####}｜范围 {min:0.####} ~ {max:0.####}");
    }
}
