# Lightwarden Lite

> **自用项目（personal use only）**
>
> 这是一个**给自己用**的插件，不是正式发布的产品。它的做法、偏移表、形状表、参数语义
> 大量参考并**使用了 [Lightwarden](https://github.com/hbyunjoe/FFXIV-Lightwarden) 的部分源码与数据结构**
> （作者 hbyunjoe，AGPL-3.0）。本仓库与原作者**没有任何关系**，不是它的官方分支，也不代表它的质量或立场。
>
> 公开只是为了方便自己多台机器安装、以及不违反 AGPL-3.0 的源码可得性要求；
> **不提供任何保证，不接 issue 承诺，不建议别人日常使用**。如果你想要完整、稳定、被维护的版本，
> 请去装原版 Lightwarden。

把 [Lightwarden](https://github.com/hbyunjoe/FFXIV-Lightwarden) 的那套图形 overhaul 搬进一个 Dalamud 插件里。
**不接管任何像素**：能写游戏自身状态的（光照方向、阴影图尺寸、脚的位置）就直接写游戏状态；
必须在 GPU 上画的（体积云、盔甲反射、软阴影、水面反射）就只往 ReShade add-on 的共享内存里喂参数。

国服环境开发（XIVLauncherCN / Dalamud API 15）。

---

## 安装（作为第三方插件源）

Dalamud 设置 → **实验性（Experimental）** → **自定义插件仓库 / Custom Plugin Repositories** → 加一行：

```
https://raw.githubusercontent.com/MISAEKU/lwlite/main/repo.json
```

国内如果 raw 打不开，用镜像（内容相同）：

```
https://cdn.jsdelivr.net/gh/MISAEKU/lwlite@main/repo.json
```

然后到插件列表里搜 `Lightwarden Lite` 安装。

> 装不上时，先把这一行从自定义插件仓库里**删掉**，重启游戏（Dalamud 会把第三方仓库的 json
> 缓存在内存里，不重启会继续用旧的），再加回来。

不想加插件源也可以手动装：[Releases](https://github.com/MISAEKU/lwlite/releases) 里下 `LightwardenLite.zip`，
解压到 `%APPDATA%\XIVLauncherCN\devPlugins\LightwardenLite\` 即可（和开发版同一位置）。

> 插件源的机制：`repo.json` 里写 `AssemblyVersion` 与 `DownloadLinkInstall` / `DownloadLinkUpdate` /
> `DownloadLinkTesting`，Dalamud 拿它比对本地版本、取下载地址。
> **注意字段名**：Dalamud 认的是这三个 `DownloadLink*`，不认老式的单个 `DownloadLink`——
> 写成后者插件能列出来，但点安装会直接失败。
>
> 每次发版要做的是 —— 换 `dist/` 里的包、更新 `repo.json` 里的 `AssemblyVersion` 与三个下载地址、
> 打个 `v<版本>` 标签推上去。下载地址用 jsDelivr 的**标签**地址（`@v0.8.15.0`），标签一变就是新地址，
> 不会被缓存卡住。
>
> 但 `repo.json` **本身**用的是 `@main` 分支地址，jsDelivr 对分支有缓存（约 12 小时）。
> 所以推完 `repo.json` 之后要清一次缓存，否则镜像地址还会返回旧 json：
>
> ```
> https://purge.jsdelivr.net/gh/MISAEKU/lwlite@main/repo.json
> ```

**前提**：需要自备 ReShade add-on（`Lightwarden.addon64`，原版自带）。本仓库**不分发**它，
也不分发任何游戏本体文件 —— 没有它，云 / 盔甲反射 / 水面 / 软阴影这些都不会出现，
只有太阳方向、阴影图尺寸、台阶、IK 仍然有效。

## 它做什么

| 模块 | 做法 | 默认 |
|---|---|---|
| 真实太阳方向 | 钩 `env.handover`，把 `EnvManager+0x4F0` 的光行进方向改写为指向天上看得见的太阳，阴影跟着太阳走 | 开 |
| 太阳滑行 | 指数插值（默认 tau 0.35 s），角度差 > 8° 直接贴合 | 0.35 s |
| 阴天抬升 | 云量查天气表 → 把光往天顶抬（离天顶至少 8°） | 0.6 |
| 黄昏抬升 | 太阳低于 20° 时额外往天上收（压掉低角度阴影的锯齿） | 关 |
| 阴影图尺寸 | 钩 `shadowmap.init`，在 Original 之前改写 `int* size`，让游戏自己按新尺寸建图 | 3072 |
| 台阶平滑 | 钩落地函数，在 Original 之前改 `DrawOffset.Y` | 开 |
| 足部 IK | 钩 `anim.update`，两骨解析解 + 落脚状态机，写回 Havok 姿势 | 开 |
| 体积云 | 往 `Local\Lightwarden.Atmos.v1` 写云参数；云底/厚度/云型等七项按天气查形状表 | 开 |
| 盔甲金属反射 | 同映射 Gear 区：抛光 / 反射亮度 / 头发 / 老装备金属按新的算 | 开 |
| 角色补光 | 同映射 CamLight 区：只打在角色身上的补光，眼睛高光与轮廓光跟随 | 开 |
| 装备反射 / 角色 / 水面 | `Local\FFXIVDofBridge.v1 +256` 那块大结构里的若干位，逐位读改写 | 视项而定 |

## 它不做什么

- 不 hook ReShade、不 `CreateTexture2D`、不在 Present 后面重画画面。
- 体积云 / 盔甲反射 / 软阴影 / 水面这些**画面**由 ReShade add-on（`Lightwarden.addon64`）渲染，
  本插件只负责把参数写进两块命名共享内存，并读回执确认"它到底画了没有"。
- 不包含、也不分发那个闭源的 add-on。要让它跑起来，你需要自己装原版 add-on。

## 一个必须知道的前提

那块 3840 字节的阴影大结构**由原版 Lightwarden 插件每帧整块发布**（即使它的总开关关着，
它也会把各字段写成"不改变"的合法值）。本插件对它的写入是"只翻自己那一位"，
所以**依赖原版插件在跑**：

- 原版在跑 → 心跳新鲜 → 我们翻的位合法、并且当帧生效；
- 原版停了 → 心跳过期 → 我们自动停止写入（HUD 与 `/lwlite dof` 会显示原因）。

这个设计写在这里，是为了避免"为什么装了没反应"的无谓排查。

## 构建

需要 .NET 10 SDK 与 Dalamud 开发包（`addon\Hooks\dev` 下的 `Dalamud.dll` 等）。

```powershell
# 默认路径是本机的；别处构建用参数覆盖即可
dotnet build -c Release -p:DalamudDevDir="C:\path\to\Hooks\dev\" -p:DevPluginsDir="C:\path\to\devPlugins\LightwardenLite\"
```

`build.ps1` 会把构建、按版本号留快照、生成清单 json、部署到 `devPlugins` 一次做完，
并在最后校验「json 的 AssemblyVersion == dll 的 FileVersion」「InternalName == 文件名」。
注意：脚本本身是 UTF-8 **with BOM**，清单 json 必须**无 BOM**。

## 命令

```
/lwlite status                          总览
/lwlite sun on|off                      真实太阳方向
/lwlite light                           只读打印光照常量块
/lwlite shadow on|off                   阴影图尺寸
/lwlite clouds | clouds on|off          体积云
/lwlite clouds preset light|standard|high
/lwlite gear | gear on|off              盔甲反射诊断 / 开关
/lwlite gear polish 0.8 | shine 1.3 | hair 0.76 | cam 0.53 | camnight 0.21 | refl on|off
/lwlite camlight on|off                 角色补光
/lwlite char | char skin|trans|hair|capsule on|off
/lwlite water | water refl|take on|off | rough 0.05 | sharp 30 | ripple 4
/lwlite dof | dof dump                  大结构诊断 / 落盘
/lwlite steps | ik | ik test | ik lift  台阶平滑与 IK
/lwlite report | hud | ui               诊断报告 / 状态牌 / 设置窗口
```

## 许可证与来源（重要）

**AGPL-3.0**（见 `LICENSE`）。

本项目**使用了 Lightwarden 的部分代码与数据结构**（作者 hbyunjoe，AGPL-3.0）：
共享内存布局（`SharedLayout` 的偏移表）、逐天气形状表、云的三层缓动、
装备 / 角色 / 水面的参数语义与回执位义，都是从其公开源码逐项对照照抄的；
`Game/AtmosClouds.cs`、`Game/AtmosGear.cs`、`Game/ShadowBridge.cs` 里的表与偏移可以直接对照原版源码验证。

原项目：<https://github.com/hbyunjoe/FFXIV-Lightwarden>

按 AGPL-3.0，本仓库以同一许可证公开，且**不收取任何费用**。如果你再分发编译好的插件，
请一并提供本仓库源码（或指向它的链接）。

本仓库**不包含**原版闭源的 ReShade add-on（`Lightwarden.addon64`），也不包含任何游戏本体文件 ——
那部分不在 AGPL 范围内，也不在本仓库授权范围内。

## 免责

这是一个**自用**插件：会修改游戏内存与游戏自己的状态。只用在你自己的账号上，风险自负；
不用于商业用途；不保证能用、不保证不崩。原作者与本仓库作者都不为你的使用后果负责。
