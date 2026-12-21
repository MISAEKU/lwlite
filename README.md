# lwlite / Slk

> **自用项目（personal use only）**
>
> 这是一个**给自己用**的插件，不是正式发布的产品。它的做法、偏移表、形状表、参数语义
> 大量参考并**使用了 [Lightwarden](https://github.com/hbyunjoe/FFXIV-Lightwarden) 的部分源码与数据结构**
> （作者 hbyunjoe，AGPL-3.0）。本仓库与原作者**没有任何关系**，不是它的官方分支，也不代表它的质量或立场。
>
> 公开只是为了方便自己多台机器安装、以及不违反 AGPL-3.0 的源码可得性要求；
> **不提供任何保证，不接 issue 承诺，不建议别人日常使用**。如果你想要完整、稳定、被维护的版本，
> 请去装原版 Lightwarden。

把 [Lightwarden](https://github.com/hbyunjoe/FFXIV-Lightwarden) 的实用功能搬进 Dalamud 插件。
**不接管任何像素**：只写游戏自身状态。0.9 起完全移除对 ReShade add-on（`Lightwarden.addon64`）的依赖。

国服环境开发（XIVLauncherCN / Dalamud API 15）。

---

## 两个插件（0.10 起拆分）

| 插件 | InternalName | 内容 | 命令 |
|---|---|---|---|
| **lwlite** | `LightwardenLite` | 真实太阳方向（含阴天/黄昏抬升）+ 太阳阴影图尺寸 | `/lwlite` |
| **Slk** | `Slk` | 足部 IK（原 lwlite 的 IK 部分，含精确碰撞网格与扫描预览）+ 开发者实时调参面板 | `/slk` |

- **台阶平滑已移除**（实测无效果）：不在 lwlite，也不在 Slk。
- 两个插件互相独立，可单独装、单独开关；配置各存各的（`pluginConfigs/LightwardenLite.json`、`pluginConfigs/Slk.json`）。
- 源码：lwlite 在仓库根（`LwPlugin.csproj` → `LightwardenLite.dll`），Slk 在 `Slk/`（`Slk.csproj` → `Slk.dll`）。

## 安装（作为第三方插件源）

Dalamud 设置 → **实验性（Experimental）** → **自定义插件仓库 / Custom Plugin Repositories** → 加一行：

```
https://raw.githubusercontent.com/MISAEKU/lwlite/main/repo.json
```

国内如果 raw 打不开，用镜像（内容相同）：

```
https://cdn.jsdelivr.net/gh/MISAEKU/lwlite@main/repo.json
```

然后到插件列表里搜 `lwlite` 或 `Slk` 安装。

> 装不上时，先把这一行从自定义插件仓库里**删掉**，重启游戏（Dalamud 会把第三方仓库的 json
> 缓存在内存里，不重启会继续用旧的），再加回来。

不想加插件源也可以手动装：[Releases](https://github.com/MISAEKU/lwlite/releases) 里下 `LightwardenLite.zip` / `Slk.zip`，
分别解压到 `%APPDATA%\XIVLauncherCN\devPlugins\LightwardenLite\` 和 `%APPDATA%\XIVLauncherCN\devPlugins\Slk\`。

> 插件源的机制：`repo.json` 里写 `AssemblyVersion` 与 `DownloadLinkInstall` / `DownloadLinkUpdate` /
> `DownloadLinkTesting`，Dalamud 拿它比对本地版本、取下载地址。一个仓库的 `repo.json` 是数组，可以列多个插件。
>
> 每次发版要做的是 —— 换 `dist/` 里的包、更新 `repo.json` 里的 `AssemblyVersion` 与三个下载地址、
> 打个 `v<版本>` 标签推上去（`build.ps1 -Package` 会一次做完这些）。下载地址用 jsDelivr 的**标签**地址
> （`@v0.10.0.0`），标签一变就是新地址，不会被缓存卡住。
>
> 但 `repo.json` **本身**用的是 `@main` 分支地址，jsDelivr 对分支有缓存（约 12 小时）。
> 所以推完 `repo.json` 之后要清一次缓存，否则镜像地址还会返回旧 json：
>
> ```
> https://purge.jsdelivr.net/gh/MISAEKU/lwlite@main/repo.json
> ```

**前提**：不需要任何 add-on 或原版插件，安装任一插件即可；所有保留功能独立生效。

## lwlite 做什么

| 模块 | 做法 | 默认 |
|---|---|---|
| 真实太阳方向 | 钩 `env.handover`，把光照行进方向改写为指向天上看得见的太阳，阴影跟着太阳走 | 开 |
| 太阳滑行 | 指数插值（默认 tau 0.35 s），角度差 > 8° 直接贴合 | 0.35 s |
| 阴天抬升 | 云量查天气表 → 把光往天顶抬（离天顶至少 8°） | 0.6 |
| 黄昏抬升 | 太阳低于 20° 时额外往天上收（压掉低角度阴影的锯齿） | 关 |
| 阴影图尺寸 | 钩 `shadowmap.init`，在 Original 之前改写 `int* size`，让游戏自己按新尺寸建图 | 3072 |

## Slk 做什么

| 模块 | 做法 | 默认 |
|---|---|---|
| 足部 IK | 钩 `anim.update`：局部姿势批量写回 + 骨盆同帧下沉 + 脚修正弹簧 + 动画弯曲平面定膝 + IK 残差限速 | 开 |
| 精确碰撞网格 | 直接读游戏 BGCollision 真实地面三角形，脚底 4×3 足迹拟合支撑平面（失败回退射线） | 开 |
| 扫描预览 | 游戏内画 9×9 地面网格与五条真实 IK 射线 | 开 |
| 开发者实时调参 | 设置窗口里 70+ 滑块（响应/弹簧/残差限速、上限/角度/门限、地面检测/射线/写回、LegIk、精确网格），默认值 = 0.9.0.0 写死常量，拖动下一帧生效并自动存盘 | — |

## 它不做什么

- 不依赖 ReShade add-on、不 hook ReShade、不接管像素；体积云 / 盔甲反射 / 角色补光 / 透光 / 水面 / 共享阴影结构已在 0.9 全部移除；台阶平滑与低地沉身在 0.10 移除。

## 构建

需要 .NET 10 SDK 与 Dalamud 开发包（`addon\Hooks\dev` 下的 `Dalamud.dll` 等）。

```powershell
# 两个插件一起构建、留快照、部署到 devPlugins、生成清单并校验
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
# 加 -Package 还会重打 dist\*.zip 并更新 repo.json
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 -Package
```

也可以单独构建：

```powershell
dotnet build -c Release                       # lwlite  -> bin\Release\LightwardenLite.dll
dotnet build Slk\Slk.csproj -c Release        # Slk     -> Slk\bin\Release\Slk.dll
```

默认路径是本机的；别处构建用 `-p:DalamudDevDir="C:\path\to\Hooks\dev\"` 覆盖。
注意：脚本本身是 UTF-8 **with BOM**，清单 json 必须**无 BOM**。

## 命令

```
# lwlite
/lwlite status                       总览
/lwlite sun on|off                   真实太阳方向
/lwlite shadow on|off                阴影图尺寸
/lwlite light                        打印环境光照块
/lwlite sig                          太阳 / 阴影图定位诊断
/lwlite report | hud | ui            诊断报告 / 状态牌 / 设置窗口

# Slk
/slk                                  打开设置/调参窗口
/slk status | on|off                  足部 IK 状态 / 开关
/slk lift <cm> | lowreach <秒>        模拟抬高 / 悬空脚吸脚时间
/slk exact on|off | scan on|off       精确碰撞网格 / 实时扫描预览
/slk sig | addr <rva> | test          定位诊断 / 手动指定 RVA / 强制测试
/slk hud | ui                         状态牌 / 设置窗口
```

## 许可证与来源（重要）

**AGPL-3.0**（见 `LICENSE`）。

本项目**使用了 Lightwarden 的部分代码与数据结构**（作者 hbyunjoe，AGPL-3.0）：
足部 IK 的数学/状态机移植自 `Character/FootIk.cs`、`Character/FootPlan.cs`、`Character/LegIk.cs`（现位于 `Slk/Character/`）；
0.9 的 IK 姿势层另参考了 Kinesis 的局部姿势地形层思路（局部写回、骨盆同帧下沉、残差限速）。

原项目：<https://github.com/hbyunjoe/FFXIV-Lightwarden>

按 AGPL-3.0，本仓库以同一许可证公开，且**不收取任何费用**。如果你再分发编译好的插件，
请一并提供本仓库源码（或指向它的链接）。

0.9 起本插件不依赖、也不包含任何 ReShade add-on 或游戏本体文件。

## 免责

这是一个**自用**插件：会修改游戏内存与游戏自己的状态。只用在你自己的账号上，风险自负；
不用于商业用途；不保证能用、不保证不崩。原作者与本仓库作者都不为你的使用后果负责。
