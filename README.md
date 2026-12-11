# Lightwarden Lite

把 [Lightwarden](https://github.com/hbyunjoe/FFXIV-Lightwarden) 的那套图形 overhaul 搬进一个 Dalamud 插件里。
**不接管任何像素**：能写游戏自身状态的（光照方向、阴影图尺寸、脚的位置）就直接写游戏状态；
必须在 GPU 上画的（体积云、盔甲反射、软阴影、水面反射）就只往 ReShade add-on 的共享内存里喂参数。

国服环境开发（XIVLauncherCN / Dalamud API 15）。

---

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

## 许可证与来源

**AGPL-3.0**（见 `LICENSE`）。

本项目是 Lightwarden（作者 hbyunjoe，AGPL-3.0）的**派生作品**：
共享内存布局（`SharedLayout` 的偏移表）、逐天气形状表、云的三层缓动、装备/角色/水面的参数语义与回执位义，
都是从其公开源码逐项对照抄来的。原项目：<https://github.com/hbyunjoe/FFXIV-Lightwarden>

本仓库**不包含**原版闭源的 ReShade add-on（`Lightwarden.addon64`），也不包含游戏本体文件。

## 免责

会修改游戏内存与游戏自己的状态。只用在你自己的账号上，风险自负；不用于商业用途。
