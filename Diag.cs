using System;
using System.IO;
using System.Text;

namespace LightwardenLite;

/// <summary>
/// 不依赖 Dalamud 日志的自有诊断通道。
///
/// 为什么需要：上一轮"完全无效"时 dalamud.log 里一条 [LWLite] 都没有——插件根本没加载，
/// 而加载失败时 Dalamud 不一定写任何东西，等于零线索。
/// 现在只要插件被加载过，pluginConfigs/LightwardenLite/last-load.txt 里就一定有记录；
/// 文件不存在 = 插件从未被加载，问题在清单/加载路径，不在代码。
/// </summary>
internal static class Diag
{
    public static string FilePath { get; private set; } = string.Empty;

    static Diag()
    {
        try
        {
            var dir = Plugin.PluginInterface.ConfigDirectory;
            Directory.CreateDirectory(dir.FullName);
            FilePath = Path.Combine(dir.FullName, "last-load.txt");
        }
        catch
        {
            FilePath = string.Empty;
        }
    }

    public static void Write(string line)
    {
        if (FilePath.Length == 0) return;
        try
        {
            File.AppendAllText(FilePath,
                $"{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} pid={Environment.ProcessId} v{Plugin.VersionText}  {line}\n",
                Encoding.UTF8);
        }
        catch
        {
            // 诊断本身不该让插件崩
        }
    }
}
