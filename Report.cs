using System;
using System.IO;
using System.Text;
using Newtonsoft.Json;
using CSEnvManager = FFXIVClientStructs.FFXIV.Client.Graphics.Environment.EnvManager;

namespace LightwardenLite;

/// <summary>
/// 一次性诊断报告（lwlite：真实太阳方向 + 阴影图尺寸）。
///
/// `/lwlite report` 把所有活数据一次性写到文件里：EnvManager 读数、太阳/阴影模块状态、完整配置。
/// 足部 IK 的诊断报告在 Slk 插件里（/slk status 等）。
/// </summary>
internal static unsafe class Report
{
    public static string FilePath { get; private set; } = string.Empty;

    public static string Write(Plugin plugin)
    {
        var sb = new StringBuilder();
        var cfg = plugin.Config;

        sb.AppendLine("===== lwlite 诊断报告 =====");
        sb.AppendLine($"时间      : {DateTime.Now:yyyy-MM-dd HH:mm:ss}");
        sb.AppendLine($"版本      : {Plugin.VersionText}");
        sb.AppendLine($"进程      : pid={Environment.ProcessId}");
        sb.AppendLine($"启用      : 真实太阳={cfg.EnableTrueSun} 阴影图={cfg.EnableShadowRes} HUD={cfg.ShowHud}");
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
            Plugin.Log.Error(ex, "[lwlite] 写报告失败");
            return "写入失败：" + ex.Message;
        }
        return FilePath;
    }
}
