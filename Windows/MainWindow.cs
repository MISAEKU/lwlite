using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;

namespace LightwardenLite.Windows;

/// <summary>
/// 设置窗口。只有两块，每块一个总开关 —— 关掉就等于没装。
/// 不再有"十几个效果滑块"：那正是 0.3/0.4 把画面搞坏的来源。
/// </summary>
public sealed class MainWindow : Window
{
    private readonly Plugin plugin;

    public MainWindow(Plugin plugin)
        : base("Lightwarden Lite###LWLiteMain", ImGuiWindowFlags.NoCollapse)
    {
        this.plugin = plugin;
        Size = new Vector2(640, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public override void Draw()
    {
        var cfg = plugin.Config;

        ImGui.TextDisabled($"v{Plugin.VersionText} · 只写游戏自己的状态，不接管任何像素");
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

        // ── 足部 IK ──
        if (ImGui.CollapsingHeader("足部 IK", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var ik = cfg.EnableFootIk;
            if (ImGui.Checkbox("启用足部接地##ik", ref ik)) { cfg.EnableFootIk = ik; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("游戏动画更新钩子 + 两骨解析解");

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

            var low = cfg.FootIkLowGround;
            if (ImGui.Checkbox("低点判定：脚底下沉也跟着走（实验）##iklow", ref low)) { cfg.FootIkLowGround = low; plugin.Save(); }
            ImGui.TextDisabled("脚趾探到更低的地面时脚掌朝低点俯下去（最大 25°）；脚底地面低于根平面时也把身体压低去够。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("低点下沉上限比例（站/走统一）##iklowshare", ref cfg.FootIkLowWalkShare, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("低点模式走路时下压可用的比例（相对 MaxDrop）。原版固定 0.4。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("悬空脚吸脚时间 (s)##iklowreach", ref cfg.FootIkLowReachTime, 0.05f, 1.5f, "%.2f s"))
                plugin.Save();
            ImGui.TextDisabled("站立时脚底地面低于根平面（含一脚站高处、一脚悬空）：身体视觉压低（不动 Position），这只脚伸腿吸到下方平台。");

            var scan = cfg.FootIkScanPreview;
            if (ImGui.Checkbox("实时扫描预览（地形网格 + 射线）##ikscan", ref scan)) { cfg.FootIkScanPreview = scan; plugin.Save(); }
            ImGui.TextDisabled("游戏内画 9×9 地面网格与五条真实 IK 射线；蓝=低、绿=逻辑平面、橙=高。也可用 /lwlite ik scan on|off。");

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

        // ── 台阶平滑 ──
        if (ImGui.CollapsingHeader("台阶平滑（走楼梯不跳）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var ss = cfg.EnableStepSmooth;
            if (ImGui.Checkbox("启用##steps", ref ss)) { cfg.EnableStepSmooth = ss; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("把 Position.Y 的台阶跳从画面上扣掉再补回");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("回位时间 (s)##stepsettle", ref cfg.StepSettle, 0.05f, 0.5f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("越小越硬、回位越快。0.15 是原版默认。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("单台阶上限 (m)##steplargest", ref cfg.StepLargest, 0.2f, 1.2f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("一次高度变化超过这个就当跳跃，不追赶。0.7 是原版默认。");

            ImGui.Spacing();
            ImGui.TextWrapped("状态：" + plugin.Steps.Status);
            ImGui.TextDisabled($"钩子：{plugin.Steps.HookStatus}｜调用 {plugin.Steps.DrawCalls}｜" +
                               $"跟踪 {plugin.Steps.Tracked}｜累计台阶 {plugin.Steps.StepsTaken}｜最大 {plugin.Steps.Largest:0.###} m");
        }

        // ── 体积云 ──
        if (ImGui.CollapsingHeader("体积云（add-on 渲染，这里只喂参数）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var c = plugin.Clouds;

            // 总开关：这一行的勾选框就是「快速开关」
            var on = cfg.EnableClouds;
            if (ImGui.Checkbox("启用体积云##clouds", ref on)) { cfg.EnableClouds = on; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled(c.Rendering ? "add-on 确认在画"
                : c.Publishes == 0 ? "参数还没发出去"
                : c.AddonMinor == 0 ? "add-on 没在跑"
                : "已写入，add-on 未回报");

            var hide = cfg.CloudHideGame;
            if (ImGui.Checkbox("遮住游戏自己的云##cloudhide", ref hide)) { cfg.CloudHideGame = hide; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("不遮会两层叠在一起发灰");

            ImGui.Spacing();
            ImGui.TextDisabled("一键档位：");
            ImGui.SameLine();
            if (ImGui.Button("轻量##cloudp0")) { plugin.ApplyCloudPreset(0); }
            ImGui.SameLine();
            if (ImGui.Button("标准（原版预设）##cloudp1")) { plugin.ApplyCloudPreset(1); }
            ImGui.SameLine();
            if (ImGui.Button("高清##cloudp2")) { plugin.ApplyCloudPreset(2); }
            ImGui.TextDisabled("轻量 = 32 步 / 密度 1.2 / 不逐帧全分辨率，省显卡；标准 = 原版出货预设；高清 = 96 步 / 密度 1.9。");

            ImGui.Spacing();
            ImGui.TextDisabled("── 形状（按天气查表） ──");
            var types = cfg.CloudTypes;
            if (ImGui.Checkbox("逐天气形状表##cloudtypes", ref types)) { cfg.CloudTypes = types; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("关掉 = 986 m 一层板（难看，只用来对照）");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("破碎度 x##cloudrag", ref cfg.CloudRagged, 0f, 2f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("0 边缘光滑 / 1 表定值 / 2 两倍破碎。预设 0.59。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("塔状云高度 x##cloudtower", ref cfg.CloudTowersHeight, 0.5f, 2f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("只影响雷雨 / 晴朗积云这类「长得高」的天气，平板层云几乎不动。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("地平线塔状云 x##cloudfar", ref cfg.CloudTowersFar, 0f, 2f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("预设 0.24。调大偶尔会像远处一道淡痕。");

            var cirrus = cfg.CloudCirrus;
            if (ImGui.Checkbox("卷云（高薄云）##cloudcir", ref cirrus)) { cfg.CloudCirrus = cirrus; plugin.Save(); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("量 x##cloudcira", ref cfg.CloudCirrusAmount, 0f, 2f, "%.2f"))
                plugin.Save();
            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("卷云高度 (m)##cloudcirh", ref cfg.CloudCirrusHeight, 2000f, 20000f, "%.0f"))
                plugin.Save();

            var banks = cfg.CloudBanks;
            if (ImGui.Checkbox("云堤（深堆 + 空隙）##cloudbanks", ref banks)) { cfg.CloudBanks = banks; plugin.Save(); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("强度##cloudbanksa", ref cfg.CloudBanksAmount, 0f, 1f, "%.2f"))
                plugin.Save();

            ImGui.Spacing();
            ImGui.TextDisabled("── 渲染与光照 ──");
            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("密度倍率##cloudden", ref cfg.CloudDensity, 0.25f, 4f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("乘在「逐天气密度」上（雨 1.6 / 雷暴 2.0 …），不是绝对密度。预设 1.7。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderInt("步进次数##cloudsteps", ref cfg.CloudSteps, 16, 128))
                plugin.Save();
            ImGui.TextDisabled("越多越实、越吃显卡。预设 63。太厚 + 步数少 = 云表面起沙。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("阳光强度##cloudsun", ref cfg.CloudSun, 0f, 4f, "%.2f"))
                plugin.Save();

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("天空环境光##cloudsky", ref cfg.CloudSky, 0f, 4f, "%.2f"))
                plugin.Save();

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("淡出距离 (km)##cloudfade", ref cfg.CloudFadeKm, 1f, 200f, "%.0f"))
                plugin.Save();

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("云量偏移##cloudcover", ref cfg.CloudCoverOffset, -1f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("在天气云量上整体加减。想让云更多就往右。");

            var every = cfg.CloudEvery;
            if (ImGui.Checkbox("每帧全分辨率##cloudevery", ref every)) { cfg.CloudEvery = every; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("关掉省显卡，但快镜头下容易看见爬行");

            var shadows = cfg.CloudShadows;
            if (ImGui.Checkbox("云影（关安全模式才生效）##cloudshadow", ref shadows)) { cfg.CloudShadows = shadows; plugin.Save(); }

            var safe = cfg.CloudSafeMode;
            if (ImGui.Checkbox("安全模式（只写 Clouds 段）##cloudsafe", ref safe)) { cfg.CloudSafeMode = safe; plugin.Save(); }
            ImGui.TextDisabled("布局抄自 add-on 1.208.1，本机是 1.207.3。云影 + 中层云在别的区，版本挪过位置就会踩别人的字段。");

            ImGui.Spacing();
            // 实发值 —— 这一行是唯一能证明「参数真发出去了」的东西
            ImGui.TextWrapped($"实发：云量 {c.CoverSent:0.00}｜底 {c.ShapeSent.BaseM:0} m｜厚 {c.ShapeSent.ThickM:0} m"
                            + $"｜型 {c.ShapeSent.Type:0.00}｜破 {c.ShapeSent.Ragged:0.00}｜风 {c.ShapeSent.Wind:0} m/s"
                            + $"｜卷云 {c.ShapeSent.Cirrus:0.00}｜塔状 {c.ShapeSent.Towers:0.00}｜密度 {c.DensitySent:0.00}");
            ImGui.TextDisabled($"天气 {c.Weather}｜区域 {c.Zone}｜发布 {c.Publishes} 次｜add-on 版本 {c.AddonMinor}"
                             + $"｜回执 0x{c.AddonStatus:X8}");
            ImGui.TextWrapped("状态：" + c.Status);
        }

        // ── 盔甲金属反射 ──
        if (ImGui.CollapsingHeader("盔甲（金属）反射", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var g = plugin.Gear;

            var on = cfg.EnableGear;
            if (ImGui.Checkbox("启用##gear", ref on)) { cfg.EnableGear = on; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled(g.GearLive ? "add-on 有这套功能" : "add-on 没这套功能（需要 1.0+）");

            var refl = cfg.GearReflection;
            if (ImGui.Checkbox("开反射管线（refl）##gearref", ref refl)) { cfg.GearReflection = refl; plugin.Save(); }
            ImGui.SameLine();
            {
                var rw = plugin.ReflLast;
                var txt = rw.Ok
                    ? (rw.Idle ? "已在目标值" : $"已写入 {rw.Before} → {rw.After}")
                    : (rw.Why.Length > 0 ? "未写：" + rw.Why : "还没试过");
                ImGui.TextWrapped(txt);
            }
            ImGui.TextDisabled("这一位在另一块 2976 字节的大结构里。只翻一位是合法的 —— 前提是原版 Lightwarden 插件在跑，"
                             + "它每帧会把其余字段写成合法值。它一停，我们就一个字都不写。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("抛光##gearpl", ref cfg.GearPolish, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("金属「磨过」的程度。0 = 游戏自己的材质，预设 0.8。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("反射亮度##gearsh", ref cfg.GearShine, 1f, 4f, "x%.2f"))
                plugin.Save();
            ImGui.TextDisabled("装备反射的强度倍率。1 = 不加强，预设 1.28。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("头发抛光##gearhair", ref cfg.HairPolish, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("预设 0.76。");

            var older = cfg.OlderMetalLikeNewer;
            if (ImGui.Checkbox("老装备的金属按新装备算##gearold", ref older)) { cfg.OlderMetalLikeNewer = older; plugin.Save(); }
            ImGui.TextDisabled("旧资料片的装备材质里没有金属通道；打开后按新的方式推断。预设开。");

            ImGui.BeginDisabled(!cfg.OlderMetalLikeNewer);
            var oSun = cfg.OlderMetalSun;
            if (ImGui.Checkbox("旧材质也吃太阳##gearods", ref oSun)) { cfg.OlderMetalSun = oSun; plugin.Save(); }
            var oSharp = cfg.OlderMetalSharp;
            if (ImGui.Checkbox("旧材质高光更锐##gearodp", ref oSharp)) { cfg.OlderMetalSharp = oSharp; plugin.Save(); }
            var oLamps = cfg.OlderMetalLamps;
            if (ImGui.Checkbox("旧材质也吃灯光##gearodl", ref oLamps)) { cfg.OlderMetalLamps = oLamps; plugin.Save(); }
            var oCam = cfg.OlderMetalCamera;
            if (ImGui.Checkbox("旧材质也吃相机补光##gearodc", ref oCam)) { cfg.OlderMetalCamera = oCam; plugin.Save(); }
            var oBare = cfg.OlderMetalBare;
            if (ImGui.Checkbox("旧材质补一点裸露金属##gearodb", ref oBare)) { cfg.OlderMetalBare = oBare; plugin.Save(); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("量##gearodbk", ref cfg.OlderMetalBareAmount, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.EndDisabled();

            var view = cfg.GearMetalView;
            if (ImGui.Checkbox("调试视图（旧材质金属量染成品红）##gearview", ref view)) { cfg.GearMetalView = view; plugin.Save(); }

            ImGui.Spacing();
            ImGui.TextWrapped("回执：" + g.GearText());
            ImGui.TextDisabled($"GearRefl.Status 0x{g.GearStatus:X8}｜这一帧 {g.GearDrawn} 个装备重画｜{g.GearMicros / 1000.0:0.00} ms");
            ImGui.TextDisabled("回执说「一个都没画」= 装备反射总开关没开。那个位在另一块 2976 字节的大结构里，还没动。");
        }

        // ── 角色补光 ──
        if (ImGui.CollapsingHeader("角色补光（只打在角色身上）", ImGuiTreeNodeFlags.DefaultOpen))
        {
            var g = plugin.Gear;

            var on = cfg.EnableCamLight;
            if (ImGui.Checkbox("启用##cam", ref on)) { cfg.EnableCamLight = on; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled("从你的视角给角色补一盏灯，世界不受影响");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("白天强度##camday", ref cfg.CamLight, 0f, 2f, "x%.2f"))
                plugin.Save();
            ImGui.TextDisabled("1 = 游戏自己的值。预设 0.53（比游戏略暗，所以立体感更强）。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("夜里强度##camnight", ref cfg.CamLightNight, 0f, 2f, "x%.2f"))
                plugin.Save();
            ImGui.TextDisabled("预设 0.21。按太阳仰角在两者之间插值。");

            var eyes = cfg.CamLightEyes;
            if (ImGui.Checkbox("眼睛高光跟着补光变暗##cameyes", ref eyes)) { cfg.CamLightEyes = eyes; plugin.Save(); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("紧密度##cameyesk", ref cfg.CamLightEyesStrength, 0f, 1f, "%.2f"))
                plugin.Save();
            ImGui.TextDisabled("1 = 完全跟随；0 = 眼睛不管补光（近景会显得亮得不自然）。");

            var rim = cfg.GearRimFollow;
            if (ImGui.Checkbox("装备轮廓光跟着补光变暗##gearim", ref rim)) { cfg.GearRimFollow = rim; plugin.Save(); }
            ImGui.SameLine();
            ImGui.SetNextItemWidth(160);
            if (ImGui.SliderFloat("轮廓光强度##gearimk", ref cfg.GearRim, 0f, 2f, "x%.2f"))
                plugin.Save();

            ImGui.Spacing();
            ImGui.TextWrapped("回执：" + g.CamText());
            ImGui.TextDisabled($"实发 x{g.CamLightSent:0.00}（夜权重 {plugin.Gear.Night:0.00}）｜CamLight.Status 0x{g.CamStatus:X8}"
                             + $"｜角色着色器 {g.CamShadersReading}/{g.CamShadersDeclaring}");
        }

        // ── 角色与阴影（另一块共享内存，只读） ──
        if (ImGui.CollapsingHeader("角色与阴影（另一块共享内存，只读）"))
        {
            var f = Game.ShadowBridge.ReadCached();

            if (!f.Exists)
            {
                ImGui.TextWrapped("没打开 Local\\FFXIVDofBridge.v1：" + f.Error);
                ImGui.TextWrapped("add-on 没在跑。软阴影 / 装备反射总开关 / AO / GI / 皮肤头发透光全在这块里，"
                                + "没有 add-on 就没有可写的地方。");
            }
            else
            {
                ImGui.TextWrapped($"magic 0x{f.Magic:X8}｜version {f.Version}（本机按 {Game.ShadowBridge.Version} 写）｜seq {f.Seq}");
                ImGui.TextWrapped($"add-on {f.AddonMinor}（{Game.ShadowBridge.VersionText(f.AddonMinor)}）｜status 0x{f.AddonStatus:X8}：{Game.ShadowBridge.ShadowStatusText(f)}");
                ImGui.TextWrapped($"插件心跳 {Game.ShadowBridge.AgeText(f.PluginTick)}｜addon 心跳 {Game.ShadowBridge.AgeText(f.AddonTick)}");

                ImGui.Separator();
                ImGui.TextWrapped($"装备反射 refl {(f.ReflEnabled != 0 ? "开" : "关")} ×{f.ReflIntensity:0.00}"
                                + $"｜画 {f.ReflRuns}｜替代 {f.ReflSubst}");
                ImGui.TextWrapped($"AO {(f.AoEnabled != 0 ? "开" : "关")} 跑 {f.AoRuns}"
                                + $"｜GI {(f.GiEnabled != 0 ? "开" : "关")} 跑 {f.GiRuns}"
                                + $"｜皮肤 {(f.SkinEnabled != 0 ? "开" : "关")} 画 {f.SkinDraws}");
                ImGui.TextWrapped($"胶囊 flags 0x{f.CapsuleFlags:X8}｜透光 flags 0x{f.TransFlags:X8}｜头发 flags 0x{f.HairFlags:X8}");

                if (!f.VersionOk)
                {
                    ImGui.TextWrapped("版本号对不上 —— 字段顺序可能动过，所以只报告不解释。先在游戏里跑 /lwlite dof 看结论。");
                }
                else if (f.PluginTick == 0 || (ulong)Environment.TickCount64 - f.PluginTick > 2000)
                {
                    ImGui.TextWrapped("插件心跳停了：原版插件不在跑，这块结构里是上一次的残留值。"
                                    + "只翻一位没用（add-on 不认过期的心跳），要接管只能整块发布。");
                }
                else
                {
                    ImGui.TextWrapped("有别的进程正在按帧维护这块结构 —— 我们写一位会被它下一帧覆盖。");
                }
            }

            ImGui.Spacing();
            if (ImGui.Button("把这 2976 字节写成文件（dof-structure.txt）##dofdump"))
            {
                var path = Game.ShadowBridge.Dump();
                Plugin.Print(path.EndsWith(".txt", StringComparison.OrdinalIgnoreCase)
                    ? "大结构已落盘：" + path
                    : path);
            }
            ImGui.SameLine();
            ImGui.TextDisabled("只读。拿到字节才能确定字段顺序，才谈得上写。");
        }

        // ── 角色部分（另一块共享内存，只翻开关位） ──
        if (ImGui.CollapsingHeader("角色与阴影（同一块大结构，只翻开关）"))
        {
            ImGui.TextWrapped("这几项和装备反射一样住在 Local\\FFXIVDofBridge.v1 +256 那块 2976 字节里。"
                            + "原版 Lightwarden 插件每帧把整块写成合法状态，我们只翻自己的那一位。");
            ImGui.TextDisabled("强度 / 质量 / 半径这些数值**不归我们管** —— 用的是你在原版 Lightwarden 里保存的值。"
                             + "所以这里只有开/关，没有滑杆。");
            ImGui.Separator();

            var f = Game.ShadowBridge.ReadCached();

            var skin = cfg.SkinSubsurface;
            if (ImGui.Checkbox("皮肤次表面散射##charskin", ref skin)) { cfg.SkinSubsurface = skin; plugin.Save(); }
            ImGui.TextDisabled($"大结构 SkinEnabled={(f.Exists ? f.SkinEnabled.ToString() : "?")}｜回执：画了 {f.SkinDraws}｜status 0x{f.SkinStatus:X8}");
            ImGui.TextWrapped(plugin.SkinLast.Text("皮肤次表面"));

            var trans = cfg.SkinTransmission;
            if (ImGui.Checkbox("皮肤透光（阳光透过皮肤）##chartrans", ref trans)) { cfg.SkinTransmission = trans; plugin.Save(); }
            ImGui.TextDisabled($"大结构 TransFlags=0x{(f.Exists ? f.TransFlags : 0):X8}｜回执：画了 {f.TransDrawn}");
            ImGui.TextWrapped(plugin.TransLast.Text("皮肤透光"));

            var hair = cfg.HairTransmission;
            if (ImGui.Checkbox("头发透光##charhair", ref hair)) { cfg.HairTransmission = hair; plugin.Save(); }
            ImGui.TextDisabled($"大结构 HairFlags=0x{(f.Exists ? f.HairFlags : 0):X8}｜半透 {f.HairSemiDrawn}｜深度 status {f.HairDepthStatus}");
            ImGui.TextWrapped(plugin.HairLast.Text("头发透光"));

            var caps = cfg.CapsuleShadows;
            if (ImGui.Checkbox("角色胶囊阴影（在身上补一层接触阴影）##charcaps", ref caps)) { cfg.CapsuleShadows = caps; plugin.Save(); }
            ImGui.TextDisabled($"大结构 CapsuleFlags=0x{(f.Exists ? f.CapsuleFlags : 0):X8}｜回执：画了 {f.CapsuleDrawn}");
            ImGui.TextWrapped(plugin.CapsuleLast.Text("胶囊阴影"));

            ImGui.Spacing();
            ImGui.TextDisabled("软阴影 / AO / GI 也在同一块里，但它们是整场景的，改的是整个世界而不只是角色 —— 没放进这一栏。");
        }

        // ── 水面 ──
        if (ImGui.CollapsingHeader("水面（反射 + 数值）"))
        {
            var f = Game.ShadowBridge.ReadCached();

            var wr = cfg.WaterReflection;
            if (ImGui.Checkbox("水面反射##waterrefl", ref wr)) { cfg.WaterReflection = wr; plugin.Save(); }
            ImGui.SameLine();
            ImGui.TextDisabled(f.Exists ? $"大结构 ReflWater={f.ReflWater}" : "大结构读不到");
            ImGui.TextWrapped(plugin.WaterLast.Text("水面反射"));
            ImGui.TextDisabled($"回执：这一帧做了 {f.WaterRuns} 次｜替补/跳过 {f.WaterSubst}"
                             + $"｜当前内存 粗糙 {f.WaterRough:0.000} / 清晰 {f.WaterSharp:0} / 波纹 {f.WaterRipple:0.00}");

            ImGui.Separator();

            var take = cfg.TakeWaterValues;
            if (ImGui.Checkbox("接管水面数值（粗糙 / 清晰 / 波纹）##watertake", ref take)) { cfg.TakeWaterValues = take; plugin.Save(); }
            ImGui.TextWrapped("默认不接管：这三个数是原版每帧写进去的（就是你原版里保存的那套）。"
                            + "打开后改成我们写，原版的值会被覆盖 —— 为了调水才需要。");

            ImGui.BeginDisabled(!cfg.TakeWaterValues);
            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("粗糙度##waterrough", ref cfg.WaterRough, 0f, 1f, "%.3f"))
                plugin.Save();
            ImGui.TextDisabled("0 = 镜面，越大越糊。原版默认 0.05。");

            ImGui.SetNextItemWidth(240);
            {
                // 1~2000 用对数滑杆，否则前 90% 的行程都在几乎无变化的区间
                var lv = MathF.Log10(Math.Clamp(cfg.WaterSharp, 1f, 2000f));
                if (ImGui.SliderFloat("清晰度##watersharp", ref lv, 0f, MathF.Log10(2000f), "10^%.2f = %.0f"))
                {
                    cfg.WaterSharp = Math.Clamp(MathF.Pow(10f, lv), 1f, 2000f);
                    plugin.Save();
                }
            }
            ImGui.TextDisabled("越大反射越锐（越像镜子）。原版默认 30，你这台机器原版里是 200。");

            ImGui.SetNextItemWidth(240);
            if (ImGui.SliderFloat("波纹##waterripple", ref cfg.WaterRipple, 0f, 32f, "%.1f"))
                plugin.Save();
            ImGui.TextDisabled("水面起伏的幅度。原版默认 4，你这台机器原版里是 1.5。");
            ImGui.EndDisabled();

            ImGui.TextWrapped(plugin.WaterValsLast.Text("水面数值"));
            ImGui.TextDisabled("平面反射（Planar）没接：它在 planarFlags 里是十几个子位拼出来的一个字，"
                             + "只翻 bit0 得到的是原版不会产生的组合，所以宁可不动。");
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
        ImGui.TextDisabled("/lwlite status · sun on|off · clouds on|off · clouds preset light|standard|high · ik on|off · report");
    }
}
