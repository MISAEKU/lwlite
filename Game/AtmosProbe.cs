using System;
using System.IO;
using System.IO.MemoryMappedFiles;

namespace LightwardenLite.Game;

/// <summary>
/// 握手探针：看原版 Lightwarden 的 ReShade add-on 在不在跑、是哪个版本。
///
/// 为什么需要这一块：用户机器上的 <c>game\Lightwarden.addon64</c>（11.9 MB）是**原版插件的
/// 渲染器本体**，体积云、盔甲反射、皮肤次表面、AO 全在里面。它和 Dalamud 插件之间靠
/// 一块 4096 字节的命名共享内存 <c>Local\Lightwarden.Atmos.v1</c> 通信：
///
///   - add-on（C++，闭源）负责**画**，并往这块内存写自己的版本号、状态、量到的数据
///   - Dalamud 插件（C#，AGPL 开源）负责**算参数**，往同一块内存写云量/云底高度/步数…
///
/// 所以"要不要自己写 ReShade 钩子"这个问题，前半段答案是不用 —— 渲染器已经在硬盘上了。
/// 缺的只是参数。这份协议的偏移表在原版源码 <c>SharedLayout.g.cs</c> 里是公开的。
///
/// 这个探针只读不写，一次性回答三件事：那块内存存不存在、magic 对不对、add-on 版本号是多少。
/// </summary>
internal static class AtmosProbe
{
    public const string MappingName = @"Local\Lightwarden.Atmos.v1";

    /// <summary>'LWAT' —— 原版 AtmosBridge 写进偏移 0 的 magic。</summary>
    public const uint Magic = 0x5441574C;

    private const int Size = 4096;

    // 以下偏移来自原版 SharedLayout.g.cs 的 AtmosLayout.Fog / Lamp 区块，不是猜的
    private const int FogMagic = 0;
    private const int FogVersion = 4;
    private const int FogSeq = 8;
    private const int FogAddonMinor = 128;
    private const int LampAddonMinor = 1244;

    /// <summary>只读探测，返回一段给人看的结论。</summary>
    public static string Probe()
    {
        MemoryMappedFile? file = null;
        MemoryMappedViewAccessor? view = null;
        unsafe
        {
            try
            {
                try
                {
                    // 只打开、不 CreateOrOpen：不存在就说明 add-on 连内存都没建
                    file = MemoryMappedFile.OpenExisting(MappingName, MemoryMappedFileRights.ReadWrite);
                }
                catch (FileNotFoundException)
                {
                    return $"没有找到 {MappingName}\n"
                         + "→ 原版 add-on 没在跑。要么 ReShade 没带 add-on 支持，要么 game\\Lightwarden.addon64 没被加载。\n"
                         + "  看 game\\ReShade.log 里有没有 Lightwarden 的加载记录。";
                }

                view = file.CreateViewAccessor(0, Size, MemoryMappedFileAccess.Read);
                byte* p = null;
                view.SafeMemoryMappedViewHandle.AcquirePointer(ref p);
                try
                {
                    var at = p + view.PointerOffset;
                    var magic = *(uint*)(at + FogMagic);
                    var ver = *(int*)(at + FogVersion);
                    var seq = *(int*)(at + FogSeq);
                    var minor = *(uint*)(at + FogAddonMinor);
                    var minor2 = *(uint*)(at + LampAddonMinor);

                    var ok = magic == Magic;
                    var sb = new System.Text.StringBuilder();
                    sb.Append($"{MappingName}：{(ok ? "存在且 magic 正确" : "存在但 magic 不对")}\n");
                    sb.Append($"  magic=0x{magic:X8}{(ok ? "（'LWAT'）" : "（期望 0x5441574C）")}  version={ver}  seq={seq}\n");
                    sb.Append($"  add-on 版本号：Fog 区 {minor} / Lamp 区 {minor2}");

                    if (!ok)
                        sb.Append("\n  → 内存是空的。多半是我们这边先建了这块内存（原版插件加载时会 CreateOrOpen），"
                                + "而 add-on 没跟上。退出游戏重进一次再看。");
                    else if (minor == 0 && minor2 == 0)
                        sb.Append("\n  → 版本号是 0：add-on 建了内存但没写版本，或者版本比这个字段还老。");
                    else
                        sb.Append($"\n  → add-on 活着。原版拿它做功能门槛（比如体积云需要 ≥ CloudsAddonMinor，日光是 252）。"
                                + "\n  下一步就能按 SharedLayout.g.cs 的偏移往里写云参数了。");
                    return sb.ToString();
                }
                finally { view.SafeMemoryMappedViewHandle.ReleasePointer(); }
            }
            catch (Exception ex)
            {
                return "读取共享内存失败：" + ex.GetType().Name + " " + ex.Message;
            }
            finally
            {
                try { view?.Dispose(); } catch { }
                try { file?.Dispose(); } catch { }
            }
        }
    }
}
