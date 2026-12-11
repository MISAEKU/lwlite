using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using CSEnvManager = FFXIVClientStructs.FFXIV.Client.Graphics.Environment.EnvManager;
using CSGameObject = FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject;

namespace LightwardenLite;

/// <summary>
/// 一次性诊断报告。
///
/// 存在的理由：这个插件到目前为止的每一轮返工，都是因为"我改的东西在游戏里到底读到什么"
/// 只能靠猜。`/lwlite report` 把所有活数据一次性写到文件里，拿这个文件就能定位到底是
/// 偏移读错了、值被游戏覆盖了，还是钩子没扫到 —— 而不是再来一轮"我猜这样应该行"。
/// </summary>
internal static unsafe class Report
{
    public static string FilePath { get; private set; } = string.Empty;

    public static string Write(Plugin plugin)
    {
        var sb = new StringBuilder();
        var cfg = plugin.Config;

        sb.AppendLine("===== Lightwarden Lite 诊断报告 =====");
        sb.AppendLine($"时间      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"版本      : {Plugin.VersionText}");
        sb.AppendLine($"进程      : pid={Environment.ProcessId}");
        sb.AppendLine($"启用      : 真实太阳={cfg.EnableTrueSun} 足部IK={cfg.EnableFootIk} HUD={cfg.ShowHud}");
        sb.AppendLine();

        // ── 环境 / 时间 ──
        sb.AppendLine("── EnvManager ──");
        try
        {
            var env = CSEnvManager.Instance();
            if (env == null)
            {
                sb.AppendLine("  EnvManager = null（未登录 / 加载中）");
            }
            else
            {
                var b = (byte*)env;
                sb.AppendLine($"  指针       : 0x{(nint)env:X}");
                sb.AppendLine($"  DayTime    : {env->DayTimeSeconds:0} 秒 = {env->DayTimeSeconds / 3600f:0.00} 时");
                sb.AppendLine($"  ActiveWeather: {env->ActiveWeather}");

                var travel = *(System.Numerics.Vector3*)(b + 0x4F0);
                var sky = *(System.Numerics.Vector3*)(b + 0x690);
                var colour = *(System.Numerics.Vector3*)(b + 0x500);
                sb.AppendLine($"  +0x4F0 光行进方向 : ({travel.X:0.0000}, {travel.Y:0.0000}, {travel.Z:0.0000})" +
                              $"  长={travel.Length():0.0000}  仰角={Game.TrueSun.Elevation(-travel):0.0}°");
                sb.AppendLine($"  +0x690 天上太阳   : ({sky.X:0.0000}, {sky.Y:0.0000}, {sky.Z:0.0000})" +
                              $"  长={sky.Length():0.0000}  仰角={Game.TrueSun.Elevation(sky):0.0}°");
                sb.AppendLine($"  +0x500 光颜色     : ({colour.X:0.0000}, {colour.Y:0.0000}, {colour.Z:0.0000})");
            }
        }
        catch (Exception ex) { sb.AppendLine("  读取失败：" + ex.Message); }
        sb.AppendLine();

        // ── 体积云 ──
        sb.AppendLine("── 体积云（add-on 共享内存） ──");
        try
        {
            var c = plugin.Clouds;
            sb.AppendLine($"  挂接       : {(c.Attached ? "是" : "否")}｜发布 {c.Publishes} 次");
            sb.AppendLine($"  add-on 版本: {c.AddonMinor}" + (c.AddonMinor >= 10000
                ? $"  (= 1.{c.AddonMinor / 100 - 100}.{c.AddonMinor % 100})" : ""));
            sb.AppendLine($"  回执状态   : 0x{c.AddonStatus:X8}｜序号 {c.AddonSeq}｜{(c.Rendering ? "确认在画" : "未确认")}");
            sb.AppendLine($"  当前状态   : {c.Status}");
            sb.AppendLine($"  天气 / 区域: {c.Weather} / {c.Zone}");
            sb.AppendLine($"  实发形状   : 底 {c.ShapeSent.BaseM:0} m｜厚 {c.ShapeSent.ThickM:0} m｜型 {c.ShapeSent.Type:0.00}"
                        + $"｜破 {c.ShapeSent.Ragged:0.00}｜风 {c.ShapeSent.Wind:0} m/s｜卷云 {c.ShapeSent.Cirrus:0.00}｜塔状 {c.ShapeSent.Towers:0.00}");
            sb.AppendLine($"  云量 / 密度: 实发 {c.CoverSent:0.000}（缓动 {c.CoverNow:0.000}）｜实发密度 {c.DensitySent:0.000}");
        }
        catch (Exception ex) { sb.AppendLine("  读取失败：" + ex.Message); }
        sb.AppendLine();

        // ── 盔甲反射 + 角色补光 ──
        sb.AppendLine("── 盔甲金属反射 / 角色补光（add-on 的 Gear + CamLight 区） ──");
        try
        {
            var g = plugin.Gear;
            sb.AppendLine($"  发布次数   : {g.Publishes}｜夜权重 {g.Night:0.000}");
            sb.AppendLine($"  盔甲状态   : {g.GearText()}");
            sb.AppendLine($"  GearRefl   : Status 0x{g.GearStatus:X8}｜画 {g.GearDrawn} 个 / {g.GearMicros / 1000.0:0.000} ms"
                        + $"｜有这套功能 {g.GearLive}｜这一帧在画 {g.GearDrawing}");
            sb.AppendLine($"  盔甲实发   : 抛光 {plugin.Config.GearPolish:0.000}｜反射 x{plugin.Config.GearShine:0.000}"
                        + $"｜头发 {plugin.Config.HairPolish:0.000}｜老金属按新的算 {plugin.Config.OlderMetalLikeNewer}");
            var rw = plugin.ReflLast;
            sb.AppendLine($"  反射管线   : 配置 {(plugin.Config.GearReflection ? "开" : "关")}"
                        + $"｜{(rw.Ok ? (rw.Idle ? $"内存里本来就是 {rw.After}，没动 seq" : $"已写入 {rw.Before} → {rw.After}") : "未写：" + (rw.Why.Length > 0 ? rw.Why : "还没试过"))}");
            sb.AppendLine($"  补光状态   : {g.CamText()}");
            sb.AppendLine($"  CamLight   : Status 0x{g.CamStatus:X8}｜实发 x{g.CamLightSent:0.000}｜add-on 回报 x{g.CamScaleUsed:0.000}"
                        + $"｜缩放 {g.CamScaled} / 未接管 {g.CamLeft}");
            sb.AppendLine($"  游戏自己的 : 光 {g.CamGameDiffuse:0.000}｜高光 {g.CamGameSpecular:0.000}"
                        + $"｜皮肤 {(float.IsFinite(g.CamSkinDiffuse) ? $"{g.CamSkinDiffuse:0.000} / {g.CamSkinSpecular:0.000}" : "无")}");
            sb.AppendLine($"  角色着色器 : 在读 {g.CamShadersReading}｜声明 {g.CamShadersDeclaring}");
        }
        catch (Exception ex) { sb.AppendLine("  读取失败：" + ex.Message); }
        sb.AppendLine();

        // ── 阴影大结构（只读） ──
        sb.AppendLine("── 阴影 / 角色大结构 Local\\FFXIVDofBridge.v1 +256（只读，2976 B） ──");
        try
        {
            var d = Game.ShadowBridge.Read();
            if (!d.Exists)
            {
                sb.AppendLine("  不存在 : " + d.Error + "（add-on 没在跑）");
            }
            else
            {
                sb.AppendLine($"  头     : magic 0x{d.Magic:X8}（期望 0x4853574C）｜version {d.Version}（本机按 {Game.ShadowBridge.Version} 写）｜seq {d.Seq}");
                sb.AppendLine($"  add-on : {d.AddonMinor}（{Game.ShadowBridge.VersionText(d.AddonMinor)}）｜status 0x{d.AddonStatus:X8}"
                            + $"｜{Game.ShadowBridge.ShadowStatusText(d)}｜心跳 {Game.ShadowBridge.AgeText(d.AddonTick)}");
                sb.AppendLine($"  插件   : 心跳 {Game.ShadowBridge.AgeText(d.PluginTick)}");
                sb.AppendLine($"  阴影   : 开 {d.Enabled}｜软度 {d.Softness:0.00}｜最锐 {d.Sharpest:0.00}｜最远 {d.MaxCaster:0} m"
                            + $"｜PCF {d.PcfTaps}｜搜索 {d.SearchTaps}｜对比 {d.Compare}｜时域 {d.Temporal}");
                sb.AppendLine($"  回执   : 替换 {d.Replaced}｜画 {d.Draws}｜编译失败 {d.CompileFailed}");
                sb.AppendLine($"  反射   : refl {d.ReflEnabled}｜x{d.ReflIntensity:0.000}｜质量 {d.ReflQuality}｜画 {d.ReflRuns}｜替代 {d.ReflSubst}");
                sb.AppendLine($"  AO/GI  : ao {d.AoEnabled}（跑 {d.AoRuns}）｜gi {d.GiEnabled}（跑 {d.GiRuns}）");
                sb.AppendLine($"  皮肤   : {d.SkinEnabled}｜画 {d.SkinDraws}｜status 0x{d.SkinStatus:X8}");
                sb.AppendLine($"  角色   : 胶囊 0x{d.CapsuleFlags:X8}/{d.CapsuleDrawn}｜透光 0x{d.TransFlags:X8}/{d.TransDrawn}"
                            + $"｜头发 0x{d.HairFlags:X8}/{d.HairSemiDrawn}（深度 {d.HairDepthStatus}）");
                sb.AppendLine($"  水面   : refl {d.ReflWater}｜做了 {d.WaterRuns}｜替补 {d.WaterSubst}"
                            + $"｜粗糙 {d.WaterRough:0.000}｜清晰 {d.WaterSharp:0}｜波纹 {d.WaterRipple:0.00}｜雾 {d.WaterHaze:0.00}｜天空 {d.WaterSky:0.00}");
                sb.AppendLine($"  水面接管: {(cfg.TakeWaterValues ? "开" : "关")}｜{plugin.WaterValsLast.Text("水面数值")}"
                            + $"｜PlanarFlags 0x{d.PlanarFlags:X8}（没接）");
                sb.AppendLine($"  我们翻的: 皮肤 {plugin.SkinLast.Text("皮肤次表面")}｜透光 {plugin.TransLast.Text("皮肤透光")}"
                            + $"｜头发 {plugin.HairLast.Text("头发透光")}｜胶囊 {plugin.CapsuleLast.Text("胶囊阴影")}");
            }
        }
        catch (Exception ex) { sb.AppendLine("  读取失败：" + ex.Message); }
        sb.AppendLine();

        // ── 太阳 ──
        sb.AppendLine("── 真实太阳方向 ──");
        sb.AppendLine($"  启用     : {cfg.EnableTrueSun}");
        sb.AppendLine($"  状态     : {plugin.Sun.Status}");
        sb.AppendLine($"  钩子     : {plugin.Sun.HookStatus}  调用={plugin.Sun.GetHookCalls()}  指针匹配={plugin.Sun.GetMatched()}  改写={plugin.Sun.GetWrites()}");
        sb.AppendLine($"  仰角     : 游戏 {plugin.Sun.GameElevation:0.0}° → 使用 {plugin.Sun.UsedElevation:0.0}°（天上 {plugin.Sun.SkyElevation:0.0}°）");
        sb.AppendLine($"  配置     : 最低仰角={cfg.SunMinElevation:0.#}°  强度={cfg.SunAmount:0.##}  滑行={cfg.SunSmoothSeconds:0.##}s  白天={plugin.Sun.IsDay}");
        sb.AppendLine($"  阴天抬升 : 天气={plugin.Sun.Weather} 云量={plugin.Sun.Cover:0.00} 多抬={plugin.Sun.LiftDegrees:0.#}°" +
                      $"（强度={cfg.OvercastLiftAmount:0.##} 离天顶>={cfg.OvercastLeastFromUp:0.#}° 黄昏={cfg.DuskLiftStrength:0.##}@{cfg.DuskLiftBand:0.#}°）");
        sb.AppendLine();

        // ── 阴影图 ──
        sb.AppendLine("── 太阳阴影图 ──");
        var sh = plugin.Shadows;
        sb.AppendLine($"  启用     : {cfg.EnableShadowRes}  想要宽度={cfg.ShadowSunWidth}");
        sb.AppendLine($"  状态     : {sh.Status}");
        sb.AppendLine($"  钩子     : {sh.HookStatus}  重建={sh.Remakes}  请求={sh.Requested}  采纳={sh.Honoured}");
        sb.AppendLine($"  游戏原值 : {sh.GameW}×{sh.GameH}（{sh.Strips} 级模块）");
        sb.AppendLine($"  请求     : {sh.RequestW}×{sh.RequestH}");
        sb.AppendLine($"  实际     : {sh.ActualW}×{sh.ActualH}  采纳={sh.HonouredNow?.ToString() ?? "还没重建"}");
        sb.AppendLine();

        // ── 台阶平滑 ──
        sb.AppendLine("── 台阶平滑 ──");
        var st = plugin.Steps;
        sb.AppendLine($"  启用     : {cfg.EnableStepSmooth}  回位={cfg.StepSettle:0.##}s  单台阶上限={cfg.StepLargest:0.##}m");
        sb.AppendLine($"  状态     : {st.Status}");
        sb.AppendLine($"  钩子     : {st.HookStatus}  调用={st.DrawCalls}");
        sb.AppendLine($"  平滑中   : {st.Smoothing} 个角色，跟踪 {st.Tracked}，累计台阶 {st.StepsTaken}，最大 {st.Largest:0.###} m");
        sb.AppendLine();

        // ── 足部 IK ──
        sb.AppendLine("── 足部 IK ──");
        var feet = plugin.Feet;
        sb.AppendLine($"  启用     : {cfg.EnableFootIk}");
        sb.AppendLine($"  状态     : {feet.Status}");
        sb.AppendLine($"  钩子     : 建立={feet.Hooked} 调用={feet.GetHookCalls()} 本帧={feet.CallsPerFrame} 非主线程={feet.OffThread}");
        sb.AppendLine($"  角色     : {feet.Characters} 个，本帧修正 {feet.Adjusting}，累计解算 {feet.Solved}");
        sb.AppendLine($"  抬起/下压: 最大抬起 {feet.LargestLift:0.###} m，最大下压 {feet.LargestDrop:0.###} m");
        sb.AppendLine($"  射线     : 上帧 {feet.RaysLastFrame} 条");
        sb.AppendLine($"  写回保持 : {feet.KeptOk}/{feet.KeptOf}");
        sb.AppendLine($"  漏斗     : {feet.Funnel()}");
        sb.AppendLine($"  活数值   : {feet.Live()}");
        sb.AppendLine($"  去离群   : 拦下 {feet.Outliers} 次（很大说明射线一直在台阶边缘擦边）");
        sb.AppendLine($"  配置     : 他人={cfg.FootIkOthers} 走跑={cfg.FootIkWalk} 表情={cfg.FootIkEmotes} " +
                    $"侧倾={cfg.FootIkRoll} 软膝={cfg.FootIkSoftKnee} 裙={cfg.FootIkSkirt:0.##} " +
                    $"响应={cfg.FootIkResponse:0.##}x 去离群={cfg.FootIkRayFilter} 下台阶沉身={cfg.FootIkRootSeen}");
        sb.AppendLine();

        // ── 玩家骨骼 ──
        sb.AppendLine("── 玩家骨架 ──");
        try
        {
            var local = Plugin.ObjectTable.LocalPlayer;
            if (local == null) sb.AppendLine("  没有本地玩家");
            else
            {
                sb.AppendLine($"  实体     : 0x{local.Address:X}  {local.Name}");
                sb.AppendLine(feet.BoneDump((CSGameObject*)local.Address).Replace("\n", "\n  "));
            }
        }
        catch (Exception ex) { sb.AppendLine("  读取失败：" + ex.Message); }
        sb.AppendLine();

        // ── 配置 ──
        sb.AppendLine("── 完整配置 ──");
        try { sb.AppendLine(JsonConvert.SerializeObject(cfg, Formatting.Indented)); }
        catch (Exception ex) { sb.AppendLine("序列化失败：" + ex.Message); }

        try
        {
            var dir = Path.Combine(Plugin.PluginInterface.ConfigDirectory.FullName);
            Directory.CreateDirectory(dir);
            FilePath = Path.Combine(dir, "report.txt");
            File.WriteAllText(FilePath, sb.ToString(), new UTF8Encoding(false));
        }
        catch (Exception ex)
        {
            Plugin.Log.Error(ex, "[LWLite] 写报告失败");
            return "写入失败：" + ex.Message;
        }
        return FilePath;
    }
}
