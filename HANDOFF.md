# LightwardenLite — 交接文档

> 用途：换人接手时，读完这一份就能继续动手，不必回溯聊天记录。
> 最后更新：2026-12-12 03:58（对应版本 **0.7.1.0**，已部署到 devPlugins）

---

## 0. 先读这一段：三个版本各自死在哪

### 0.3 / 0.4 —— 在 Present 后面重画整幅画面

假太阳、假阴影、假云、假 AO、假反射。结构性死结，跟参数调得好不好无关：

- 它不是"在画面上加一层效果"，而是**替代游戏的画面**。任何一处不对，用户看到的都是全屏级错误：
  发灰、出波纹、像被套了一层膜、亮部爆掉、暗部糊成一片。
- 拿不到 GBuffer（法线/材质），只能从深度猜法线 → AO 有 halo、反射糊、皮肤次表面做不了。

整条管线连同 `Render/` 已删除（快照在 `.snapshots\v0.4.*`）。

### 0.5 —— 只写游戏状态，但两个功能都是自己重新发明轮子

- **IK 骨链找错**：用了 `asi_a / asi_b / asi_c`。真实人形骨架是 **`asi_a → asi_b → asi_d → asi_e`**
  （髋 → 膝 → 踝 → 趾），`asi_c` 只是中间骨。`/lwlite report` 里"小腿 0.047 m"就是这个 bug 的铁证。
- **IK 写回方式不对**：在 `IFramework.Update` 里改骨骼 → 被下一次动画采样覆盖；
  又手改 `LocalInSync/ModelInSync` 标志 → Havok 不认。
- **光照是乘法，不是改写**：每帧把方向加偏移、强度 × 1.35。既动不了阴影角度，还会 `1.35^n` 烧屏。
- **默认全关**：用户装上去结论只能是"全都没生效"。

### 0.6 —— 按原版插件源码硬抄（当前版本）

原作者把 **Dalamud 插件部分是开源的**：<https://github.com/hbyunjoe/FFXIV-Lightwarden>，
`plugin/` 目录 111 个 .cs，**AGPL v3**。本地已拉一份到
`C:\Users\26256\Documents\deepseek-harness\default-workspace\LW-src\FFXIV-plugin\`。

0.6 只抄两件**纯插件侧、能直接对着源码验证**的事，其余一律不做。

---

## 1. 一句话现状（0.8.15.0）

装上去**默认全开**，且都不接管像素：

| 模块 | 做法 | 源码出处 | 默认 |
|---|---|---|---|
| 真实太阳方向 | 钩 `env.handover`，改写 `EnvManager+0x4F0`（float3 光行进方向）为指向天上太阳 | `plugin/SunAngle.cs`、`SunReader.cs` | 开 |
| 太阳滑行 | 指数滑行（默认 tau=0.35s）+ 角度差 >8° 直接贴 | 替代 `SunGlide`（200 行测步长补间） | 0.35s |
| 阴天抬升 | 云量查天气表 → `SunLift` → `Lifted` 把光往天顶抬（离天顶至少 8°），拖在滑行之后 | `plugin/Overcast.cs` 的纯数学部分 | 0.6 |
| 黄昏抬升 | 太阳低于 20° 时额外往天上收（压低角度阴影锯齿，代价是没有长影子） | 同上，原版没做 | **关** |
| 太阳阴影图尺寸 | 钩 `shadowmap.init`，**Original 之前**改写 `int* size`，让游戏自己按新尺寸建图 | 替代 `ShadowMapSizes.cs`（自己造纹理热换 RTM） | 3072 |
| 台阶平滑 | 钩 `SetDrawOffset` 的落地函数，Original 之前改 `DrawOffset.Y` = 游戏偏移 + 平滑量 + IK 下压量 | `plugin/Steps.cs`、`StepState.cs` | 开 |
| 足部 IK | 钩 `anim.update`，两骨解析解 + 落脚状态机，写回 Havok 姿势 | `plugin/FootIk.cs`、`FootIkMath.cs` | 开 |
| 体积云 | 往 `Local\Lightwarden.Atmos.v1` 写云参数，**渲染在 add-on 里**（我们不画像素）；云底/厚度/云型等七项按天气查形状表（§3.1h） | `plugin/SharedLayout.g.cs` + `AtmosBridge.PublishClouds` + `Clouds.cs` | 开（安全模式） |
| 盔甲金属反射 | 同上映射的 **Gear 区 280..304**：抛光 / 反射亮度 / 头发 / 老装备金属按新的算（§3.1j） | `AtmosBridge.PublishGear` | 开 |
| 角色补光 | 同上映射的 **CamLight 区 304..352**：只打在角色身上的补光，眼睛高光与装备轮廓光跟随（§3.1j） | `AtmosBridge.PublishCameraLight` | 开 |
| 角色部分（皮肤/透光/头发/胶囊） | 大结构里各自**只翻一位**：`SkinEnabled` 288 / `TransFlags` 2664 bit0 / `HairFlags` 2696 bit0 / `CapsuleFlags` 2632 bit0（§3.1l） | `PublishShadows` 的对应实参 | **关**（怕替你改画面） |
| 装备反射管线 refl | `Local\FFXIVDofBridge.v1 +256` 那块 2976 B 里**只翻一位**：`ReflEnabled`。写入前验 magic/version/心跳，不合就一个字不写。这是让装备反射**真的开始画**的那一位（§3.1k） | `SharedBridge.PublishShadows` 的 `refl:` 实参 | 开（依赖原版插件在跑） |
| 水面 | 大结构里翻一位 `ReflWater`(260)；三个数值（粗糙 272 / 清晰 280 / 波纹 284）**只在打开「接管」时**才由我们写（§3.1m） | `PublishShadows` 的 `reflWater:` / `waterRough:` 等 | 反射开 / 数值不接管 |
| 阴影 / 角色大结构 | 同一块结构：除上面两行翻的几位之外**全部只读** —— 报 magic/version/两个心跳/refl·ao·gi·skin·胶囊·透光·头发的开关与回执，并能原样落盘（`/lwlite dof`、`/lwlite dof dump`）（§3.1k） | `SharedBridge.PublishShadows` 的对照面 | 只读 |
| 光照探针 | `/lwlite light` 只读打印 `EnvState+0x20` 的 16 个 float | `plugin/LightingControls.cs` 的前置工作 | 只读 |

关掉任一项 → 立刻回到游戏原样（我们不缓存任何东西，游戏下一帧自己写回去）。

### 不能做的（已在 ReShade 插件端，未开源）

体积云、环境光遮蔽、护甲反射、皮肤透光/眼睛高光、水面反射、雨雪、路灯光照——
全部在 ReShade add-on 里（README 原文：三部分 = ReShade 插件端 + ReShade 效果 + Dalamud 插件，
只有第三部分开源）。而且那正是把 4090 跑到 30 fps 的部分，4060 Laptop 本来也不该开。

**不要再试图"近似"这些。** 0.3/0.4 试过了。

---

## 2. 文件结构

```
LwPlugin/
├─ Plugin.cs              入口：每帧 gating、命令、Dispose
├─ Configuration.cs       v5 配置（默认全开）
├─ Report.cs              /lwlite report → pluginConfigs\LightwardenLite\report.txt
├─ Diag.cs                早期启动日志（排查"根本没构造"）
├─ Game/TrueSun.cs        ★ 真实太阳方向 + 滑行 + 阴天抬升 + /lwlite light 探针
├─ Game/OvercastLift.cs   ★ 阴天抬升的纯数学（SunLift / Lifted / 天气云量表）
├─ Game/ShadowMaps.cs     ★ 太阳阴影图尺寸（改游戏初始化参数，不造纹理）
├─ Character/
│   ├─ FootIk.cs          ★ IK 主体：骨架解析、射线、写回、钩子
│   ├─ Steps.cs           ★ 台阶平滑：钩落地函数，改 DrawOffset.Y
│   ├─ StepState.cs       ★ 台阶状态机（原样移植）
│   ├─ LegIk.cs           ★ 两骨解析解 + 四元数工具（原样移植）
│   └─ FootPlan.cs        ★ 落脚状态机（原样移植）
├─ Windows/MainWindow.cs  设置窗口
├─ Windows/HudWindow.cs   屏幕状态牌（排障用）
├─ build.ps1              编译 + 快照 + 部署 + 5 项校验
└─ HANDOFF.md             本文
```

★ = 直接对应原版源码的文件，改动前先看原版。

---

## 3. 关键事实（都是踩过坑换来的，别再猜）

### 3.1 太阳 / 光照

| 地址 | 含义 | 备注 |
|---|---|---|
| `EnvManager + 0x4E0` | `EnvSimulator`（**内联结构体，不是指针**） | 报告里验证过：+0x4F0 读出的向量长度正好 1.0000 |
| `EnvManager + 0x4F0` | float3 **光的行进方向**（从太阳射向地面） | 指向太阳 = **取反** |
| `EnvManager + 0x500` | float3 光颜色/强度 | 原版只取 X 当 `LightIntensity` |
| `EnvManager + 0x690` | float3 **天上看得见的太阳**（单位向量） | TrueSun 的水平方位取自这里 |
| `EnvManager + 0x10` | 时间（float 秒） | 也可直接用 CS 的 `DayTimeSeconds` |

**核心 insight**：游戏把「太阳可见位置」和「打光方向」当两个独立值，后者被固定在一个陡角度上
——这就是"FF14 里见不到长影子"的原因。原版在环境交接函数里改写 +0x4F0，阴影自然跟着太阳走。

钩子签名（原版 `GameProbeTable` id=`env.handover_fn`，VerifyRva `0x74D90`）：

```
48 8B C4 48 89 58 10 48 89 70 18 48 89 78 20 55 41 54 41 55 41 56 41 57
48 8D A8 F8 FE FF FF 48 81 EC E0 01 00 00 0F 29 70 C8 0F 29 78 B8
```

delegate：`void (nint env, float dayTime, float timeScale)`。
**必须在 `Original` 之前改**——交接函数会把 +0x4F0 拷给渲染器。

`TrueSun(gameToward, sky, minElev, amount)`：
- 水平方位 = `normalize(sky.X, 0, sky.Z)`
- 仰角 = `max(elevation(sky), minElev)`，minElev 默认 15°（游戏压太高，压回去没长影子）
- 结果 = `normalize(lerp(gameToward, sunToward, amount))`

只改白天（`6h ≤ 时间 < 18h`）。夜里那颗是月亮，游戏自己的方向没问题。

**为什么要滑行**：游戏不是连续移动太阳，是按秒跳一格。照抄真实方向之后，这一跳就变成阴影方向的一顿。
原版写了 200 行 `SunGlide`（测步长再补间）解决；我们用一个更短的等价物：

```
k = 1 - exp(-dt / tau)     // tau = 0.35s；一秒一跳时 0.35s 走到 63%，1s 到 94%
角度差 > 8°                // 不是时间流逝 → 换区域 / 天气突变 / GPose 出来，直接贴过去
```

### 3.1b 阴影图尺寸

原版 `ShadowMapSizes.cs`（443 行）是**自己 CreateTexture2D 造 4 张图，再把 RTM 槽位热换掉**，
还要管引用计数、视频内存预算、级联距离重算。能跑，但偏移或格式错一个就是崩游戏。

**我们走的是另一条路（风险低得多）**：`shadowmap.init` 的第二个参数是 `int* size`，
在 **Original 之前**把它改大，让游戏自己按新尺寸建图 —— 尺寸字段、级联偏移、着色器 UV
全由游戏保持自洽，我们不碰任何纹理对象。

```
shadowmap.init 特征码（GameProbeTable，VerifyRva 0x2D98F0）：
48 89 5C 24 10 48 89 6C 24 18 48 89 74 24 20 57 41 54 41 55 41 56 41 57 48 81 EC B0 00 00 00
48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 A0 00 00 00 48 8B 02
delegate: byte (nint rtm, int* size)
```

- `strips = size[1] / size[0]`（游戏原值 10240/2048 = **5** 级模块）
- `maxW = 16384 / strips`（5 级 → 3276，所以 **4096 放不下**；3072 是能取到的最大整齐值）
- 请求：`size = (w, min(16384, w*strips))` → 3072 × 15360
- **Original 之后回读 `rtm+0x430`** 验证游戏是否采纳 → HUD 显示「请求 / 实际」

**未知**：游戏到底读不读 `size`（还是只把它当输出写回来）。读 → 零成本拿到 2.25 倍精度；
不读 → HUD 会明说「游戏忽略了尺寸参数」，那时才需要上原版那条造纹理的路。

**代价**：关掉之后已建好的大图不会自动缩回去，要等游戏自己重建（切画质 / 重进区域 / 重启）。

### 3.1c 阴天与黄昏的光方向抬升

原版 `Overcast.cs` 有 263 行，**绝大部分不是画面，是"算云量"**：按区域 + 一天 96 个时段
学习"晴天时太阳该多亮"，再用当前太阳亮度反推被云遮了多少 —— 因为那套云量既要喂给它自己的
体积云渲染器（我们不做），又要做"阴天"判断。代价是每进一个新区域要先学半小时。

**我们只留两件作用在画面上的事**（`Game/OvercastLift.cs`，纯函数，逐行移植）：

| 函数 | 作用 |
|---|---|
| `SunLift(cover, k)` | 抬升量 t = clamp(k × cover, 0, 1) |
| `Lifted(toward, t, leastFromUp)` | 把"指向太阳"的方向抬高 t 倍"它与天顶的夹角"，**罗盘方位不变**（影子还是朝原来那个方向，只是变短） |
| `TableCover(weather)` | 云量直接查原版那张「天气 → 云量」表（1 晴 0 / 3 多云 0.85 / 7 雨 1.0 / 15 雪 1.0 …），**不学习、不用热身** |

`leastFromUp` 默认 8°：抬到位后光方向至少离天顶 8°。完全垂直的光没有影子，比不抬更假。

接进 `TrueSun.BeforeHandOver` 的顺序很重要：

```
toward = TowardSun(...)      # 对准天上那颗看得见的太阳
toward = Smooth(toward)      # 指数滑行，别一顿一顿
toward = Lift(toward)        # 按云量往天顶抬
*light = -toward
```

抬升必须放在**滑行之后**。放前面的话滑行会把抬升的差值一起抹平，天气一变要等它慢慢爬过去。

**黄昏额外抬升默认 0**：太阳仰角低于 `DuskLiftBand`（20°）时按平滑曲线再往上收，
能压掉低角度下阴影贴图的锯齿，但**抬起来就等于放弃长影子** —— 而长影子正是这个插件最初的目的。
所以它是个可选旋钮，不是默认行为。

### 3.1d 「体积云 / 盔甲金属反射」为什么不自己画（0.8.7 部分推翻：云改用喂参数，见 §3.1f）

把原版 `plugin/` 里相关文件读完后的定论：

| 文件 | 实际在干什么 |
|---|---|
| `Clouds.cs` (191) | 算云量 / 云型剖面（云底高度、厚度、ragged、风、卷云、高塔），**打包发给 ReShade add-on** |
| `CloudsHn.cs` (93) | 把"云内透光 / Nubis 云形"编进 god rays 的 word 的 bit 22~31，**发给 add-on** |
| `CloudCover.cs` (221) | 反过来**读回** add-on 量出来的云层覆盖（`Local\FFXIVDofBridge.v1` 共享内存 / 文件） |
| `SharedBridge.cs` | 就是那根共享内存管道本体 |

也就是说：**云的"画"完全在 add-on 里，插件端只负责给参数、收测量值。**没有 add-on，
`Clouds.Step()` 算出来的东西一个像素都不影响。盔甲反射、皮肤 SSS、AO 同理，全在 add-on 的着色器里。

**唯一不依赖 add-on 的近似路径 —— 改游戏自己的光照比例。**
原版 `LightingControls.cs` 就是干这个的：它调 `EnvState +0x20` 起 **16 个 float**
（日光、月光、补光色、环境光强度、环境光染色……）。少一点平摊的环境光、多一点方向性日光，
金属的高光自然就"立"起来 —— 这是不用 ReShade 也能让装备看起来更贵气的唯一办法。

但它是 400 行，绝大部分在处理"游戏每帧会把模板块拷成 live 块"这件事（`live` / `copySource` /
`easeSeen` 三套指针 + 缓动）。**看不清那 16 个数各自是什么就往里写，就是 0.5 版 1.35^n 烧屏的老路。**

所以 0.8.0 先只放了一个只读探针：`/lwlite light` 打印这 16 个 float + `+0x4F0` + `+0x690`。
下一轮拿晴天 / 阴天 / 夜里的三组数值对照，确认哪个是日光、哪个是环境光，再动写。

### 3.1e ★ 这台机器上的实际情况（2026-12-12 实地查到的，非常重要）

`D:\FF14\最终幻想XIV\game\` 里躺着：

```
Lightwarden.addon64          11.9 MB   2026-12-10 装的
reshade-shaders\Shaders\     Lightwarden_Bloom / Diffusion / DoF / Finish / Grade …（编译成功）
ReShade.ini                  带 add-on 支持（freepie / swapchain_override / EST 都在）
```

`game\ReShade.log` 里：

```
[Lightwarden] Lightwarden add-on 1.207.3: loaded (the public build).
[Lightwarden] soft shadow shader ready (built-in source, cascades, 55776 bytes).
[Lightwarden] skin shader ready (built-in source, first pass, 12180 bytes).
[Lightwarden] fake highlights: g_FakeSpecularParam is 96 bytes, 9 values scaled (* below) …
```

而 `%APPDATA%\XIVLauncherCN\installedPlugins\Lightwarden\` 里还装着**原版 Dalamud 插件 1.208.1**。

**结论：体积云 / 盔甲高光 / 皮肤次表面 / AO 的渲染器全都在，而且已经在跑。**
"画"的这一半从来不是问题 —— 问题是没人给参数（原版插件没启用，add-on 拿不到 `LwOn`，于是全关）。

版本换算（`Plugin.cs:AddonVer`）：`AddonMinor >= 10000` 时显示成 `1.{minor/100-100}.{minor%100}`，
所以 `1.207.3` = **AddonMinor 30703**；我们手上的插件源码是 `MadeForAddon = 30801`，
比 add-on 新 98 个 minor —— 绝大多数功能都支持，只有最新的几条会被门槛挡掉。

**所以要「云 + 金属反射」，最短的路不是写新代码，是把原版插件 1.208.1 启用**，
然后在它自己的设置里只开想要的那几项（它有 100+ 开关，配 `CostSweep` 可以逐项扫帧成本）。

两条路各有代价：

| 做法 | 代价 | 风险 |
|---|---|---|
| 启用原版插件 1.208.1 | 0 行代码 | 和 Lite 打架：两边都钩 `env.handover` 改光方向，必须关掉一边 |
| Lite 自己往 `Local\Lightwarden.Atmos.v1` 喂参数 | 要照抄 `AtmosBridge.cs`(2073 行) + `SharedLayout.g.cs`(1186 行偏移) 的云那一块 | 字段错一个字节 = add-on 行为异常甚至崩；而且我看不到画面，只能你在游戏里确认 |

`/lwlite atmos`（0.8.1 新增）是这条路的第一步：只读那块共享内存，回答
"add-on 在不在跑、协议对不对、版本号多少"。不写任何东西。

**另一条真实的路（如果坚持不依赖闭源 add-on）**：自己写一个 C++ ReShade add-on。
本机工具链是齐的 —— `VS 2022 BuildTools 14.44`（`C:\Program Files (x86)\Microsoft Visual Studio\2022\BuildTools`）
+ `Windows SDK 10.0.26100`。但那是从零写体积云 raymarcher + SSR，几个月量级，
且出错的表现是黑屏 / 崩游戏，不是"没反应"。

### 3.1f ★★ 体积云：写 add-on 的共享内存（0.8.7）

**结论先说**：云在 add-on 里，我们只喂参数。`Game/AtmosClouds.cs`。

- 映射：`Local\Lightwarden.Atmos.v1`，**4096 字节定长**，`MemoryMappedFile.CreateOrOpen(..., ReadWrite)`。
- 开头两个 uint 是认领：`+0` = `0x5441574C`（'LWAT'），`+4` = 1。原版 `Ensure()` 就干这两行。
- `+128` 是 **add-on 自己写的版本号**（minor，30703 = 1.207.3，30801 = 1.208.1）。**为 0 = add-on 没在跑**，
  这时一个字节都别写 —— 写了没人读，还可能把别人的初始化值覆盖掉。
- Clouds 段（`RegionBase 3760, RegionSize 192`）字段见 `SharedLayout.g.cs`：

```
3760 Seq(u32,奇偶协议)   3764 Version=1      3768 PluginTick(u64)  3776 Flags
3780 Cover  3784 Base(云底m) 3788 Thickness 3792 Speed 3796 WindDeg
3800 Density 3804 Sun 3808 Sky 3812 Reach(=60000) 3816 Fade 3820 Size(=3500) 3824 Glow(=0.6)
3828 Steps —— **低 8 位步数，高 24 位打包塔状云**：(amount*255)<<8 | (heightM/50)<<16 | (-baseM/25)<<24
3832 KType 3836 KRagged 3840 KCirrus 3844 KCirrusH 3848 KBanks 3852 KTowers
3856 ASeq(add-on 回执序号) 3860 Status(add-on 回执状态，bit0 = 这一帧真在画)
```

- Flags 位：1 开 / 2 遮游戏云 / 4 每帧 / 8 调试 / 32 云型 / 64 卷云 / 128 云堤 / 256 月光 / 512 云影 /
  1024 镜像 / 2048 卷云真实高度 / 8192 天区塔状云 / 32768 中层云。
- 写入协议：读 seq → 若是奇数就进位 → 写奇数 → 写字段 → `MemoryBarrier` → 写回偶数。
  add-on 看到奇数会重试，所以中间态永远不会被读到。

**默认值取自原版出货预设**（`ShippedPresets.cs`）：Density 1.7（**倍率**）/ Steps 63 / Sun 1.39 / Sky 1.22 /
淡出 59 km / 卷云 0.38 @ 15 km / 云堤 0.6 / 塔状云 0.52 @ 5.5 km 底 −1500 m / 云影 0.8 / 月光 1.0。
**云底 / 厚度 / 风速不在这张清单里** —— 它们来自逐天气形状表，见 §3.1h。
`CloudsHeight 986 / CloudsThickness 1701 / CloudsSpeed 20` 是原版「形状表关掉时」的兜底值，**不是默认外观**。

**安全模式（`CloudSafeMode`，默认开）**：只写 `3760..3862` 这一段。
云影在 `+2688`、中层云在 `+4028`，属于**另外两个区**，各有各的 seq。
布局是从 **1.208.1** 的源码抄的，而这台机器上的 add-on 是 **1.207.3** —— 版本若有挪动，
写这两块就会踩到别人的字段。所以先只动 Clouds（它自带 seq，写坏了 add-on 会整段丢弃），
等 `/lwlite clouds` 回报「确认在画」之后再关安全模式。

**怎么验证它真的在跑**：`/lwlite clouds` 看三样 —— `add-on 版本` 不为 0、`发布` 次数在涨、
`回执状态` bit0 为 1（`add-on 确认在画`）。三样都满足说明整条链通了；
`add-on 未确认` 说明 add-on 没读或版本不认这个区。

### 3.1g 体积云闪烁的排查顺序（0.8.8）

按可能性排序，每一步都能单独验证：

1. **写得太稀** → 改成每帧写。add-on 很可能拿 `+3768 PluginTick` 当心跳/时间基准，
   10Hz 的心跳等于让它每 100 ms 看到一次时间大跳。**原版是每帧写的**（`Plugin.UpdateClouds` 里每帧 `PublishClouds`）。
2. **云量硬切** → 天气一变 `Cover` 直接跳，整片云会突然胀/缩。原版有 `clouds.Step / Ramp / StepShape` 状态机缓动。
   我们简化成 1.2 秒指数缓动。
3. **密度大 + 步数少 = 采样不足**，云表面会抖（不是闪，是「沙」）。预设里的 `1.7` 在原版是**乘在形状表密度上的倍率**，
   不是绝对值；直接当绝对值写就厚了一截。默认降到 1.1 + 64 步，并打开 flags bit4「每帧全分辨率」。
4. 以上都不对 → 用现场命令逐项试：`/lwlite clouds density|steps|sun|sky|cover|every`。
   哪一项一动就停，就是那项。参数自动存盘，不用重启游戏。

**判定口诀**：整片忽明忽暗 → 看 1、2；表面有噪点在抖 → 看 3；边缘在爬、像两层云叠着 → 是游戏自己的云没遮干净（`CloudHideGame`）。

### 3.1h ★★★ 0.8.9 定案：「云丑」是写错了参数层级，不是调参问题

0.8.7 / 0.8.8 我往 add-on 里写的云底 **986 m**、厚度 **1701 m**、风速 **20 m/s**，
来自原版预设文件里 `CloudsHeight / CloudsThickness / CloudsSpeed` 这三项 ——
**它们只在「形状表关掉」时才被用**：

```csharp
// 原版 Plugin.UpdateClouds
atmos.PublishClouds(..., types ? shape.BaseM : config.CloudsHeight,
                         types ? shape.ThickM : config.CloudsThickness,
                         types ? shape.Wind  : config.CloudsSpeed, ...);
```

预设里 `CloudsTypes: true`，所以那三项**从来没被发出去过**。我抄了它们，等于把原版
「排障用的降级外观」当成默认外观 —— 一层平板，怎么调密度和步数都不会像云。

**正确的来源是逐天气七项形状表** `Clouds.ProfileOfWeather`：

| 天气 | BaseM | ThickM | Type | Ragged | Wind | Cirrus | Towers |
|---|---|---|---|---|---|---|---|
| 1 晴 | 1800 | 900 | 0.45 | 0.30 | 8 | 0.60 | 0.00 |
| 2 晴朗 | 1400 | 2600 | 0.70 | 0.25 | 10 | 0.40 | 0.15 |
| 3 多云 | 1200 | 2200 | 0.25 | 0.35 | 12 | 0.15 | 0.00 |
| 4 雾 | 800 | 1200 | 0.05 | 0.20 | 5 | 0.10 | 0.00 |
| 5 风 | 1600 | 1400 | 0.40 | 0.80 | 30 | 0.35 | 0.00 |
| 6 强风 | 1400 | 1500 | 0.40 | 1.00 | 45 | 0.30 | 0.00 |
| 7 雨 | 900 | 2600 | 0.35 | 0.40 | 14 | 0.00 | 0.00 |
| 8 阵雨 | 1000 | 3000 | 0.55 | 0.50 | 14 | 0.10 | 0.30 |
| 9 雷 | 1100 | 5500 | 0.85 | 0.35 | 16 | 0.20 | 0.60 |
| 10 雷暴 | 1000 | 7000 | 0.90 | 0.40 | 18 | 0.10 | 0.80 |
| 11 尘暴 | 3000 | 800 | 0.20 | 0.70 | 25 | 0.20 | 0.00 |
| 12 沙暴 | 3000 | 800 | 0.20 | 0.70 | 25 | 0.20 | 0.00 |
| 13 热浪 | 3200 | 700 | 0.30 | 0.40 | 6 | 0.30 | 0.00 |
| 14 酷暑 | 3500 | 600 | 0.30 | 0.40 | 4 | 0.20 | 0.00 |
| 15 雪 | 1000 | 2900 | 0.15 | 0.20 | 8 | 0.00 | 0.00 |
| 16 暴雪 | 900 | 2700 | 0.20 | 0.60 | 30 | 0.00 | 0.00 |

七项 → 七个字段的映射：`BaseM→+3784 Base`、`ThickM→+3788 Thickness`、`Wind→+3792 Speed`、
`Type→+3832 KType`、`Ragged→+3836 KRagged`、`Cirrus→+3840 KCirrus`、`Towers→+3852 KTowers`。

**还要经过 `Trimmed()`**（配置微调，`Config` 里的四个倍率）：

```csharp
ThickM *= 1 + (TowersHeight-1) * Type     // 只有"长得高"的天气被 TowersHeight 影响
Ragged *= Raggedness倍率(0.59)  Cirrus *= CirrusAmount倍率(0.38)  Towers *= TowersFar倍率(0.24)
```

**三层缓动，一个都不能少**：

1. 云量 / 密度 —— `k = 1 - exp(-dt * 3 / 20)`（时间常数 ≈ 6.7 s，原版 `EaseSeconds = 20`）；
2. 形状表 —— 七项**分别**插值，smoothstep，`ShapeEaseSeconds = 40`。只在**天气 id 变化**时重启过渡
   （每帧比较 `record` 会一直判等，过渡永远走不完 —— 我第一版就踩了这个）；
3. 中层云 —— `k = 1 - exp(-dt * 3 / 40)`，同样 40 s。

**密度是倍率**：`density = TableDensity(天气) * config.CloudsDensity`。
`TableDensity` 只有 6 个天气不是 1：雨 1.6 / 阵雨 1.3 / 雷 1.6 / 雷暴 2.0 / 雪 1.4 / 暴雪 1.8。
0.8.7 把它当绝对值写（1.7 直接进 `+3800`），雷暴天本该 2.0×1.7=3.4 变成 1.7，晴天本该 1.7 也是 1.7
—— 结果「所有天气一样厚」，这也是「看着假」的一部分。

**其它三处同源错误（一并改了）**：

- **云量查表**：我原来 5/6/10/11/12/13/16 七项是拍的。正确的是
  表值 `4=0.55 5=0.40 6=0.55 10=0.97 11=0.50 12=0.50 13=0.10 16=0.97`，
  再叠预设覆盖 `1=0.0 2=0.35 3=0.8 7=0.96 8=0.98 9=1.0 14=0.02 15=1.0`。
- **天区塔状云**：只有 `Clouds.SkyZoneBase` 里的三张图发（401 云海 −1700 / 400 翻云雾海 −1500 /
  961 厄尔庇斯 −1500）。别的地方原版 `TowersSkyNow()` 返回 `null` → `twBits = 0`、**flags bit13 不置位**。
  我原来无条件置 bit13 并打包 0.52/5500/1500，等于在所有地图强行画塔状云。现在按 `ClientState.TerritoryType` 判。
- **云堤**：要乘 `BanksEase(cover)` —— 云量 &lt;0.25 或 &gt;0.75 时收起来（`reach = 0.25`），
  否则晴天只剩一片"灰雾"、暴雨天被堤坝撑出一堆洞。

**怎么现场判定现在写的是什么**：`/lwlite clouds` 会打出**实发**的七项
（底 / 厚 / 型 / 破 / 风 / 卷云 / 塔状）+ 实发密度 + 天气 id + 区域 id。
对不上表就说明 `Types` 被关了，或者 `Weather` 还没读到（`-1` → 按"晴朗"那条走）。
想对照「一层板有多丑」：`/lwlite clouds types off`。

**教训（比这一条本身更重要）**：原版源码里同一个参数的**默认值 / 兜底值 / 预设值 / 表值**
是四样不同的东西。抄之前必须看清那一行是 `x ? A : B` 的哪一支 ——
抄到了 `B` 支就是抄到了「出问题时的降级路径」。

### 3.1i 体积云的三个操作入口（0.8.10）

云的全部参数现在有三个入口，改完都**立刻生效 + 自动存盘**，不用重启游戏：

1. **设置窗口**（`/lwlite ui`）→「体积云」一栏。总开关、遮住游戏自己的云、三档预设、
   逐天气形状表开关，以及 13 个滑杆（破碎度 / 塔状高度 / 地平线塔状 / 卷云量 / 卷云高度 /
   云堤强度 / 密度倍率 / 步进 / 阳光 / 天空 / 淡出 / 云量偏移 / 每帧全分辨率 / 云影 / 安全模式）。
   底部固定显示**实发值**（七项形状 + 密度 + 天气 + 区域 + add-on 版本 + 回执状态字）。
2. **屏幕状态牌**（HUD）→ 一个「体积云」勾选框，点一下开关；旁边显示在画 / 未回报，
   展开显示云量、云底云厚、密度与步数。这是"快速开关"，不用开窗口。
3. **命令**：`/lwlite clouds on|off`、`/lwlite clouds preset light|standard|high`、
   以及 §3.1h 那些单项键（`density/steps/sun/sky/cover/fade/ragged/towers/far/cirrus/banks/types/every`）。

**三档预设**（`Plugin.ApplyCloudPreset`）：

| 档 | 步进 | 密度倍率 | 每帧全分辨率 | 卷云 / 云堤 |
|---|---|---|---|---|
| 轻量 | 32 | 1.2 | 关 | 关 / 关 |
| 标准（= 原版出货预设，也是"恢复预设"） | 63 | 1.7 | 开 | 开 / 开 |
| 高清 | 96 | 1.9 | 开 | 开 / 开 |

「标准」会把 12 个云参数**全部**写回 `ShippedPresets` 的值，所以它同时是恢复按钮；
它**不改** `EnableClouds` —— 换档不等于顺手帮你开关云。

**注意**：`CloudDensity` 是倍率（乘在逐天气密度上），滑杆范围 0.25~4，实际发出去的
还要再乘天气系数，最大可能在雷暴天撞到上限 4.0。想更厚先看 `/lwlite clouds` 的「密度」实发值。

### 3.1j ★★ 盔甲金属反射 + 角色补光（0.8.11）

**结论**：和云一样，**渲染在 add-on 里，插件只喂参数**，而且这两块是**独立小区**，
各有 seq 协议和 add-on 回执，不是那块 2976 字节的大结构 → 可以安全写。

| 区 | 偏移 | 内容 |
|---|---|---|
| `GearRefl`（只读回执） | 272 Status / 276 Counts | 低 16 位 = 这一帧画了几个装备，高 16 位 = CPU 微秒 |
| `Gear`（我们写） | 280 Seq / 284 Flags / 288 Polish / 292 Shine / 296 HairPolish / 300 OlderBare | |
| `CamLight`（写 + 回执） | 304 Seq / 308 Flags / 312 Scale / 316 EyeScale / 320 Status / 324 Counts / 328 GameDiffuse / 332 GameSpecular / 336 ScaleUsed / 340 Shaders / 344 SkinDiffuse / 348 SkinSpecular | |

**Gear Flags 位**：bit0+bit1 原版**硬编码为 1**（照抄）；bit2 调试视图；bit3 老金属按新的算；
bit4 老材质吃太阳；bit5 裸露金属量 > 0；bit6 更锐高光；bit7 吃灯光；bit8 吃相机补光。

**CamLight Flags 位**：`(eyes ? 3 : 1) | (on ? 4 | (round(rim*32767.5) << 16) : 0)`。
眼睛和轮廓光用 **-1 表示"不启用"**，不是 0。

**★ 关掉时写的不是 0**：原版把「不改变」定义为
`Polish 0 / Shine 1 / Hair 0 / CameraLight 1`。
`Shine` 写 0 会让金属**全黑不反光** —— 这是"关掉反而更糟"的经典陷阱。

**夜权重**：`camLightNow = Lerp(CameraLight, CameraLightNight, night)`，
`night = Clouds.NightWeight(skySunY)`（和云的月光权重同一条曲线，`(0.05 - y) / 0.17` smoothstep）。
眼睛 `pow(cam, strength)`，轮廓光 `(RimFollow ? cam : 1) * Rim`。

**回执怎么读**（这张表是唯一能证明它真在跑的凭据，照抄原版 `GearReflStatusText` / `CameraLightStatusText`）：

| GearRefl.Status | 含义 |
|---|---|
| bit3 = 0 | add-on 没有装备反射（需要 1.0+） |
| bit2 = 1 | 反射纹理建不出来（看 ReShade.log），装备保持游戏自己的反射 |
| bit0 = 0 | add-on 正在启动 |
| bit1 = 1 | 这一帧真的为重画装备算了反射 → 参数**有效** |
| bit1 = 0 | 这一帧一个都没画（视野里没角色，或反射管线没启动） |

| CamLight.Status | 含义 |
|---|---|
| bit0 = 0 | add-on 还没接管（需要 1.15+） |
| bit2 = 0 | 还没看到读这项的角色着色器（装完 add-on 要重启游戏） |
| bit4 / bit5 / bit7 | 有皮肤 / 有眼睛 / 有装备轮廓光 |
| Counts 低 16 / 高 16 | 缩放了几个角色 / 几个仍用游戏的值 |

**★ 还没做的（重要，别以为已经全通了）**：
「角色装备反射总开关」`refl` **不在这两个小区里**。它在
`SharedBridge.PublishShadows` 那块 **2976 字节的大结构**（`Local\FFXIVDofBridge.v1 + 256`，`ShadowVersion = 65`）里，
和角色阴影、GI、皮肤透光、头发透光、软阴影共用**一次整块发布**。
那必须整块写才合法（几十个字段全 0 不是合法的中间态），而这台机器的 add-on 是 **1.207.3**、
源码是 1.208.1 → 版本可能挪过位置。所以这一版**只写 Gear / CamLight 两个小区**，
用回执判断总开关活没活。回执报「一个都没画」时，才需要考虑动那块大结构 —— 那需要先把现场
2976 字节整个 dump 出来对照，不能盲写。

**顺带修的 bug**：0.8.8~0.8.10 的 `/lwlite clouds`「键 值」解析块**无条件 return**，
把 `clouds on` / `clouds off` 整个吃掉了（两个词时不进 3 词分支，直接打印用法返回）。
现在只有三个词才接管，单词命令正常落到子命令 switch。同一个坑 `gear on|off` 也踩过，一并修了。

**入口**：设置窗口「盔甲（金属）反射」「角色补光」两栏；HUD 上两个勾选框；
命令 `/lwlite gear`（诊断）、`/lwlite gear on|off`、`/lwlite camlight on|off`、
`/lwlite gear polish 0.8 | shine 1.3 | hair 0.76 | cam 0.53 | camnight 0.21 | rim 1.0 | eyes on|off | older 1|0 | view on|off`。

### 3.1k ★★ 阴影 / 角色大结构：只读探针（0.8.12）

**为什么要有这一节**：0.8.11 的回执里「这一帧画了几个装备」如果一直是 0，
唯一的原因就是 `refl` 总开关没开 —— 而 `refl` 不在这两个小区里。这一版把它读清楚，不写。

**映射全景**（`Local\FFXIVDofBridge.v1`，4096 B）：

| 偏移 | 长度 | 谁写 | 内容 |
|---|---|---|---|
| 0 | 128 | 插件 | 景深 / 太阳方向（`SharedBridge.Publish`） |
| 128 | 128 | 插件 | 浅景深球体（SceneryFx） |
| **256** | **3840** | **插件（大部分）** | **阴影大结构本体**（`PublishShadows` 一次写完），插件字段一直排到 3836 |
| 散落 | 单个字段 | add-on | 回执：`ReflRuns` 216 / `WaterRuns` 264 / `AoRuns` 144 / `WetStatus` 3492 / `RippleStatus` 3508 …（不是一段连续区） |

整块 region 是 3840 B（256..4096），源码里 `RegionSize = 3840`；
**★ 0.8.15 纠正**：原版源码那句「add-on 0.70 会在插件的 **2976** 字节之后写 CPU 时间」被误读成「插件只写前 2976 字节」。实际按偏移表，插件写的字段一直排到 **3836**（`FpDirt`），潮湿地面 3472、雨波纹 3496、水面 flags 2972 **都在 2976 之后**。add-on 的回执是**散落**在同一段里的若干字段（Status / Runs / Us），不是一段连续区域。所以视图必须开满 3840 —— 0.8.14 之前只开 2976，读到的「潮湿地面」永远是 0，原因就在这里。

**关键字段**（`MainLayout.Settings`，偏移相对 +256）：

```
0 Magic('LWSH' 0x4853574C)   4 Version(65)   8 Seq   12 Enabled
16 Softness  20 Sharpest  24 MaxCaster  28 PcfTaps  32 SearchTaps  36 Compare  40 Temporal
48 PluginTick(uint64)  ← 插件每帧写，过期＝没人维护
64 AddonStatus  68 Replaced  72 Draws  76 CompileFailed  80 AddonTick(uint64)
112 AoEnabled  144 AoRuns   152 GiEnabled  184 GiRuns
192 ReflEnabled  196 ReflIntensity  200 ReflQuality  216 ReflRuns  220 ReflSubst
288 SkinEnabled  304 SkinDraws  308 SkinStatus
1244 AddonMinor  ← add-on 版本号（20703 = 1.207.3）
2632 CapsuleFlags  2648 CapsuleDrawn   2664 TransFlags  2680 TransDrawn
2696 HairFlags  2720 HairSemiDrawn  2732 HairDepthStatus
```

**seq 协议**：`shadowSequence` 在构造时读一次取偶数，`PublishShadows` 里 `+= 1` 写奇数
→ 写全部字段 → 末尾再 `+= 1` 写偶数（`SharedBridge.cs:114` 与 `:284`）。
和云的 seq 是同一个套路，只是这块的 seq 在 `+256+8`。

**★ 0.8.13 定案：只翻一位是合法的，`refl` 已经真的开了**（这一段推翻了上面 1、3 两条）

实机 `/lwlite dof` 报「插件心跳是新的」，顺着这条线查出了整件事：

| 查到的事实 | 怎么查的 |
|---|---|
| 原版 **Lightwarden 1.208.1 装着而且在跑** | `dalamud.troubleshooting.json` → `PluginStates.Lightwarden = Loaded` |
| 它的总开关是 **关**的（`Enabled = false`） | `pluginConfigs/Lightwarden.json` |
| 但它**每帧照调 `PublishShadows` 等一整套发布** | `Plugin.cs:2201`、`:2658`、`:2668` 都是无条件调用 |
| 关着的时候它写的是「不改变」那一支 | `refl: LwOn && config.Refl` → false；`PublishGear(LwOn ? polish : 0, … ? shine : 1, …)` |
| **我们的 OnTick 在原版之后跑** | 体积云：原版每帧往同一块 Atmos 内存写 `cloudsOn = false`，我们写的云参数照样生效 |

两条合起来才是关键：

1. 块里**始终是一个完整发布过的合法状态**（原版每帧都在写，只是全填「不改变」）；
2. **谁最后写谁说了算，而我们是后者**。

所以「在原版刚写完的状态上只翻 `ReflEnabled` 一位」得到的状态，原版自己也能产生
（就是它 `config.Refl` 从 false 变 true）—— **合法**，一百多个字段不用我们填。

**`SetRefl(bool on)` 的三道门槛**（任一不过就**一个字节都不写**，并把原因报出来）：

| 检查 | 不过时的意思 |
|---|---|
| `magic == 0x4853574C` | 这块内存不归 Lightwarden |
| `version == 65` | 字段位置不可信 |
| `PluginTick` 在 1000 ms 内 | 原版插件不在跑，块里是残值，翻一位只会得到过期组合 |

写入照 seq 奇偶：读偶数 → 写 `seq+1`（奇）→ `MemoryBarrier` → 改一位 → `MemoryBarrier` → 写 `seq+2`（偶）。
读到奇数说明原版正在写，这一帧**跳过**（下一帧再来）。
值本来就是要的那个值时 **连 seq 都不动** —— 少制造一次撕裂窗口。

关掉时写 **0**：那正好是原版关着时写进去的值，不跟它打架。

**代价（必须记住）**：这条路依赖原版插件在跑。它一停，心跳过期，我们自动停止写入；
那时候要做反射只能整块发布（一百多个字段逐项抄 `Plugin.cs:2201` 那个调用点），是另一件更大的事。

**还有一条将来的雷**：如果哪天把原版的**总开关打开**（`Enabled = true`），两个插件会真的打架 ——
它也会写 `refl`、`Gear`、`CamLight`、云，谁最后写谁赢，画面会随加载顺序变。到那天只有两个选择：
关掉 Lite 的重叠区，或者禁用原版。

**0.8.12 / 0.8.12.1 做了什么**：`Game/ShadowBridge.cs`，先纯只读摸清这块结构。

- `Read()` → `Facts`（30 个字段，一个判断都不做）
- `Describe()` → `/lwlite dof`：magic / version / seq / 两个心跳 / 本帧画了几个 /
  refl·ao·gi·skin·胶囊·透光·头发的开关与回执，**末尾按现场事实给结论**（心跳过期 vs 心跳在跳，
  两种情况的含义完全不同，不能只报数不给判断）
- `Dump()` → `/lwlite dof dump`：整块 3840 B 原样写成 `dof-structure.txt`（命名字段表 + 十六进制）
- `ReadCached(1000)` → 给 UI 用，1 秒一次。**连「映射不存在」也缓存**，否则没 add-on 时每帧抛一次
  `FileNotFoundException`

**状态码别直接读那 4 个字节**：`AddonStatus` 的位义照抄原版 `SharedBridge.ShadowStatus` —— 0 没看到 / 1 在等 / 2 已替换但空闲 / 3 正在工作 / 4 着色器编译失败 / 5 游戏着色器变了；但原版判 0 是**先看 `AddonTick`**：为 0 或超过 1000 ms 没更新就一律算没在跑。`ShadowStatusText()` 做的就是这件事（0.8.12.1）。

**打开方式必须是 `OpenExisting`，不能 `CreateOrOpen`**：我们只读，就不该顺手给它建一个空块出来
（那会让 `magic = 0` 看起来像「add-on 活着但块是空的」，把排查带偏）。

**入口**：`/lwlite dof`、`/lwlite dof dump`；设置窗口「角色与阴影（另一块共享内存，只读）」一栏；
`/lwlite report` 里新增同一段。

**下一步（等现场字节）**：拿到 `dof-structure.txt` 后

1. 核对 `magic/version`，确认是 65；
2. 看 `PluginTick` 是不是新的 —— 这决定「只翻一位」有没有意义；
3. 如果心跳是新的：说明有别的进程（原版插件）在整块维护，那就是**共存问题**，不是偏移问题；
4. 如果心跳是旧的：只能我们自己整块发布，那一百多个字段的值要按原版 `Plugin.cs` 的调用点
   逐项抄（含 `aoFlags & 0xFFFFFF7E`、`*0u` 清零那些循环），不是"填默认值"。

### 3.1l ★★ 角色部分的四个开关（0.8.14）

**做法和 `refl` 完全一样**：`ShadowBridge.SetBit(offset, mask, on)` —— 原版每帧把整块写成合法状态，
我们只翻自己那一位。三道门槛（magic / version / `PluginTick` 心跳）+ seq 奇偶，一条不过就一个字不写。

| 开关 | 偏移 | 位 | add-on 回执 |
|---|---|---|---|
| 皮肤次表面散射 | 288 `SkinEnabled` | 整字 | `SkinDraws` / `SkinStatus` |
| 皮肤透光 | 2664 `TransFlags` | bit0 | `TransDrawn` |
| 头发透光 | 2696 `HairFlags` | bit0 | `HairSemiDrawn` / `HairDepthStatus` |
| 角色胶囊阴影 | 2632 `CapsuleFlags` | bit0 | `CapsuleDrawn` |

**为什么必须按位读改写、不能整字覆盖**：`HairFlags` 同一个字里还塞着
`HairEdgesMatch`(bit1) / `HairEdgesInDepth`(bit2) / 发梢阴影(bit4) / 深度不抖(256,512,1024)
以及 **bit16..23 的量化量**。整字写会把它们全清掉 —— 那些位是原版按你的配置写的，不是我们的。

**★ 这一栏只有开/关、没有滑杆，是故意的**：强度/质量/半径/最远距离这些数值**不归我们管**，
它们就是你在原版 Lightwarden 里保存的值 —— 原版每帧都会无条件写进去
（`skinQuality: config.SkinQuality`、`transStrength: config.SkinTransmissionStrength`…）。
我们如果也写数值，就是两个作者抢同一份参数；只写开关，才是一人一半、互不冲突。

**没放进来的是软阴影 / AO / GI / 太阳接触阴影**：它们在同一块里，翻一位同样合法
（`Enabled` 12 / `AoEnabled` 112 / `GiEnabled` 152 / `Contact` 88），但改的是**整个世界**而不只是角色，
而且 AO/GI 有实打实的显卡代价。要接的时候照抄这四个开关的形状就行，别顺手默认打开。

**默认全关**：每一项都会真的改画面，不该替用户决定。原版配置里
`Skin=true / SkinTransmission=true / HairTransmission=true / CapsuleShadows=false`，
想复现就按这个顺序开。

**入口**：设置窗口「角色与阴影（同一块大结构，只翻开关）」一栏；`/lwlite char`（逐项报大结构当前值 +
写入前后值 + 回执）；`/lwlite char skin|trans|hair|capsule on|off`；`/lwlite report` 里一段。

### 3.1m ★ 水面（0.8.15）

**结构上和装备反射一模一样**：`ReflWater`(260) 是一位；原版每帧把整块写成合法状态，我们只翻这一位。

| 字段 | 偏移 | 类型 | 谁在写 |
|---|---|---|---|
| `ReflWater` | 260 | 0/1 | **我们翻一位** |
| `WaterRuns` / `WaterSubst` | 264 / 268 | 回执 | add-on |
| `WaterRough` | 272 | float 0~1（默认 0.05） | 原版；打开「接管」后是我们 |
| `WaterSharp` | 280 | float 1~2000（默认 30） | 同上 |
| `WaterRipple` | 284 | float 0~32（默认 4） | 同上 |
| `WaterHaze` | 352 | float 0~4 | 原版，没接 |
| `WaterSky` | 384 | float 0~4（0 = 关掉天空倒影） | 原版，没接 |
| `WaterFlags` | 2972 | bit0 天空倒影记忆 + **bit8..15 天空纪元** + bit16..31 行走距离 | 原版，**不能整字写** |

**★ 三个数值为什么要一把「接管」的钥匙**：原版每帧也在写这三个浮点（来自你在原版里保存的设置，
这台机器上是 粗糙 0.0 / 清晰 200 / 波纹 1.5）。两边都写 = 两个作者抢同一份参数，画面会随加载顺序变。
所以默认**不接管**；打开后由我们写（`SetWaterValues`，夹取范围照抄原版 `R(...)`），
并且带对数滑杆 —— 1~2000 的线性滑杆前 90% 行程几乎看不出变化。

**没接的三样，原因各不相同**（别以为是漏了）：

- **平面反射 `PlanarFlags`(2944)**：那一个字是十几个子位拼出来的（bit0 开 / bit1..2 调试 / bit3 水面 /
  bit4 优先 / bit5 全分辨率 / bit7 关天空 / bit8 发光 / …，再叠 64/512/1024/65536/131072/262144/4194304）。
  只翻 bit0 得到的是原版不会产生的组合（平面反射开了但"水面"那一位还是 0），所以宁可不动。
  用户原版里 `Planar = False`，本来也没在用。
- **`WaterFlags`**：bit8..15 是"天空纪元"，是天空倒影缓存的键。我们瞎写一个纪元就会让缓存永远失效或永远不更新。
- **`WaterHaze` / `WaterSky`**：纯数值，原版已经在写；没有"必须翻一位"的理由，不碰。

**做错会怎样**：`ReflWater` 关着时水面只有游戏自己那点倒影（很平、几乎不反光）；打开后 add-on 接手，
用 `WaterRough`/`WaterSharp` 决定"糊到什么程度"。所以观感大半取决于那两个数，不是开关本身。

**入口**：设置窗口「水面（反射 + 数值）」一栏；`/lwlite water`（逐项报大结构现值 + 回执做了几次）；
`/lwlite water refl|take on|off`、`/lwlite water rough 0.05 | sharp 30 | ripple 4`（数值命令会自动打开接管）。

### 3.2 足部 IK

**骨名**：`j_asi_a_{l,r}` 髋 · `j_asi_b_{l,r}` 膝 · `j_asi_d_{l,r}` 踝 · `j_asi_e_{l,r}` 趾。
裙骨 `j_sk_f_a_{l,r}` / `j_sk_s_a_{l,r}`。

钩子签名（`GameProbeTable` id=`anim.update`，VerifyRva `0xD41A0`）：

```
48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA
```

delegate：`void (nint a1, nint a2)`；**先 `Original`，再解算**。

**写回（这是 0.5 失败的主因）**：

```csharp
var th = pose->AccessBoneModelSpace(map.Thigh[f], hkaPose.PropagateOrNot.Propagate);
SetRot(th, q1 * Q(th->Rotation));          // 乘上去，不是赋值
// ... knee、foot 同理
pose->GetSyncedPoseLocalSpace();            // 必须回算局部空间
```

解算起点用 `pose->GetSyncedPoseModelSpace()`，不要用未同步的 `ModelPose`。

**地面**：`BGCollisionModule.RaycastMaterialFilter(o, (0,-1,0), out hit, 1.6f)`，
起点在脚上方 0.9 m。返回 NaN 表示没打到地面 → 这只脚本帧不参与。

**腿长/站立踝高**：从 `sk->ReferencePose`（T-pose）逐骨累出模型空间位置再量，
不要从当前姿势量（当前姿势是弯的）。

**落脚状态机**（`FootPlan`）负责的：每只脚的站立/行走权重、地面弹簧、落差下压（`Drop`）。
没有它，上台阶会一跳一跳 —— 这就是"脚贴上了但看着很假"的原因。

**自检**：`CheckKept` 比较上一帧写进去的旋转这一帧还在不在，HUD 显示 `写回保持 N/M`。
M 有值而 N=0 → 姿势被动画覆盖了，写回路径错了。

### 3.2a 强制测试与"为什么它一开始没用"

`/lwlite ik test` 强制抬左腿 3 秒，绕开所有判定走同一条写回路径。3 秒后自己把结果打进聊天框。

**0.7.0 的它有个致命设计错误**：它排在 `Detour` 的 `if (!active) return;` **后面** ——
等于拿"可能已经坏掉的状态机"去验证自己。0.7.1 起强制测试排在 `active` 闸门之前，
并且会自己 `EnsureHook()`（`FootIk.Attach(interop, scanner)` 在 Plugin 构造时调一次）。

**教训（通用）**：自检不能依赖被检对象。任何"用来证明 A 坏的还是好的"的探针，
都不能把 A 当成前置条件。

### 3.2c 国服 build 的特征码风险（重要）

所有特征码都来自**全局服 7.58hf1**（原版 GameProbeTable 的 VerifiedRva）。用户跑的是
**国服客户端**，是另一个 build。RVA 必然不同，特征码**可能**对不上 ——
一条都对不上时，整块功能会静默失效，表现和"没实现"一模一样。

所以 `anim.update` 现在用 4 级回退（从最严到最松）：

```
① 48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA   （原版那条）
② 48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ??             （去掉尾巴）
③ 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA                                   （只剩中段）
④ 48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30                                       （只要开场）
```

命中后仍逐字节核对**非通配位**；核对不过会把"第几条命中、第几字节不符、实际前 24 字节"写进 Status。
命中几条、落在哪个 RVA，`/lwlite ik` 与报告里都有（`SigIndex`、`hookedAt`）。

**如果 4 条全不中**，下一步是在国服客户端里重新定位这个函数：
它的特征是"开场 `mov [rsp+8], rbx / mov [rsp+10], rsi / push rdi / sub rsp,30` +
`movss xmm0,[rcx+?]` + `mov rdi,rdx`"，用 IDA/Ghidra 按这个形状找，再看谁调用它。

### 3.2b 台阶平滑（IK 的另一半）

**为什么必须有它**：`FootPlan` 会算出 `Drop`（身体要下沉多少才够得着脚），
但那个值只有写进 **`DrawOffset.Y`** 才会真的让身体下去。上一版没地方写，
于是 IK 只能弯腿、不能降身体 —— 台阶上必然够不着地面，看起来就是"没生效"。

**钩什么**：`GameObject.Addresses.SetDrawOffset` 开头 35 字节固定，第 35 字节是 `E9` 相对跳转，
目标 = `sdo + 39 + *(int*)(sdo+35)`。还要验证 `SetPosition` 在前 64 字节内 `E8` 调用同一目标
（否则不是同一个函数）。delegate：`void (GameObject* obj)`。

**顺序**：`Detour` **先** `Before(o)` 改 `DrawOffset.Y`，**再** `Original(o)` —— 让原函数带着新值落地。

**每帧顺序（硬性）**：`Steps.Frame(...)` 必须早于 `Feet.Frame(...)`，
因为 IK 要读本帧的 `X` / `Applied`，并把 `Plan.Drop` 写回 `StepState.IkDrop`。

```
StepState.X       已经扣掉、还没补回的台阶高度差
StepState.IkDrop  IK 算出的身体下压量
StepState.Applied 当前偏移里"我们的"部分 = Written - Base - Sig
ToWrite()         Base + X + IkDrop + Sig（全为 0 时返回 null，即别动）
```

关键判定（都是原版的，别改）：
- `MinStepAt(dt) = max(0.1, 6.5*dt)` —— 低于这个不算台阶
- 高度差 > `maxStep`(0.7) 或水平位移 > 4 m → 当跳跃，`Drop()` 放弃追赶
- 连续两帧同向跳 → `Continuous`，也放弃（那是持续上升，不是台阶）
- `GameCancels` —— 游戏自己已经抵消掉的位移不算台阶
- `ReleaseAll()` 必须把 `DrawOffset.Y` 还回 `Base`，否则关掉后角色会悬空/陷地

### 3.2d 「IK 不生效」里最容易被误判的一条：**平地上它本来就不动**

这是 0.7.2 才想清楚的事，之前几轮都在这上面空转。

`FootPlan` 算的是 `shift = Level[f] - GRoot`，而 `Level[f] = GRoot + raise`，
`raise = GHeel - GRoot`。**站在平地上三个地面高度完全相同 → `raise` 恒等于 0 → `shift` 恒等于 0。**
于是 `⑥修正量够大` 这道闸门永远不通过，一帧都不写骨头 —— 这不是坏，这是原版的设计：
足部 IK 只负责"脚底下的地面和身体底下的地面不一样高"（台阶、斜坡、楼梯、浅水），
站在平地上它就应该一动不动。

所以判断"IK 到底通不通"不能看"站在平地上腿有没有动"，要看**根地面和脚地面不相等的时候**。

**两个探针，从弱到强：**

| 命令 | 走哪条路 | 能证明什么 |
|---|---|---|
| `/lwlite ik test` | 绕开 `active`、绕开 `FootPlan`，直接调 `ForceBend` | 只证明**钩子在位 + 骨链对 + 写回生效**（0.7.2 起还会报方向、残差、腿长、骨号） |
| `/lwlite ik lift 12` | **一条都不绕**：只把"左脚底下的地面"抬高 12 cm | 证明**整条链**（FootPlan → 解算 → 写回 → 不被动画覆盖）都是通的 |

`ik lift` 是 0.7.2 新增的，也是最有说服力的那个：它只改 `feetIn[0].GHeel` 这一个输入值，
`Ground()`、弹簧、权重、`LegIk.Solve`、`AccessBoneModelSpace` 全部照常跑。
左脚跟着抬起来 ⇒ IK 完全正常；左脚不动 ⇒ 拿着 `/lwlite ik` 打出来的活数值去看卡在哪。

**`/lwlite ik` 现在打两行**：漏斗七道闸门 + 活数值
（根 / 左 / 右地面 mm、踝高比 `Up`、权重 `W`、两只脚的修正量、下压量、`Kept`）。
读法：

- `①帧` 不涨 → `Framework.Update` 没在跑（插件被暂停 / 报错关了）
- `②骨架` 不涨 → `TryPose` 失败：模型不是 Human，或 `j_asi_a/b/d/e` 找不齐
- `③可接管` 不涨 → `eligible` 为假：在跳跃、在过场、`PlayerAloft`、地形朝向不竖直（`up.Y < 0.995`），
  或者**根地面射线没打中**（`|Ground[0] - pos.Y| > 0.25`）
- `③` 涨但 `⑤权重` 不涨 → `SpeedWeight` 掉了：跑太快（`Speed > 1.0` 时 `SpeedWeight → 0`），停下来就好
- `⑤` 涨但 `⑥修正` 不涨 → **正常**。地面相等，没有要修的东西（见本节开头）
- `⑥` 涨但 `⑦写入` 不涨 → `LegIk.Solve` 返回 false 或 `AccessBoneModelSpace` 返回空
- `⑦` 涨但 `保持 0/N` 且腿在抖 → 写回被下一次动画采样覆盖，`InSync`/顺序有问题

### 3.2e ★★ 特征码定位的正确做法：锚点 + .pdata 反查（0.8.4 定案，别再退回老路）

0.8.1 / 0.8.2 / 0.8.3 连续三版 IK 失效，根因只有一个：**靠函数序言认函数**。
序言是最不可靠的十个字节 —— 谁想钩这个函数，都先把它们换成一条 jmp。

**决定性证据（静态扫 `ffxiv_dx11.exe` + 解析 `.pdata` 得到）**：

| RVA | 所属函数（.pdata） | 函数开头 | 判定 |
|---|---|---|---|
| `0xD4860` | `0xD4860..0xD48CD`（0x6D） | `48 89 5C 24 08 48 89 74 24 **10** 57 48 83 EC 30 F3 0F 10 81` | **真身** |
| `0xD486A` | 同上（函数 +0xA） | `57 48 83 EC 30 F3 0F 10 81 B8 17 00 00 48 8B FA` | 0.7.x 钩的就是这里 |
| `0x40190` | `0x40190..0x402B2`（0x122） | `48 89 5C 24 08 48 89 74 24 **18** 57 48 83 EC 30 48 8B F1 48 81 C1 30 01 00 00` | 无关函数，0.8.3 误挂在这 |

`0x40190` 与真身只差第 7 字节（`18` vs `10`）和后面有没有 `F3 0F 10 81`。
第 4 条特征码 `48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30` 的两处 `??` 正好把这两处差异吞掉，
于是它匹配到一个**游戏从不调用**的函数 —— 表现就是「钩子在位、漏斗 ①②③ 有数、④ 起全 0」。

**现在（0.8.5）的定位顺序**：

```
⓪ 手动指定  /lwlite ik addr <RVA>                       逃生门，不做特征校验
① 主锚点    48 8B FA 48 8B 35 ?? ?? ?? ?? 48            全 .text 唯一(0xD4877)，活内存一致
② 中段锚点  F3 0F 10 81 ?? ?? ?? ?? 48 8B FA 48 8B 35   全 .text 唯一(0xD486F)，入口未改写时成立
③ 内建 RVA  0xD4860 直取 → FunctionOf + 同一套校验（不盲挂）
④ 宽松锚点  F3 0F 10 81 ?? ?? ?? ?? 48 8B FA            命中 2 处，靠校验筛掉
⑤ 老的四条特征码，自扫；命中后**一律折回所属函数起点**再校验
⑥ Dalamud 扫描器兜底，结果同样折叠 + 校验
```

`AcceptAnimFunction(start, size)` 三条**任一**成立才算数（`0x40 ≤ size ≤ 0x300` 是前提）：

- 函数体里含 `48 8B FA 48 8B 35 ?? ?? ?? ?? 48`（主锚点，最硬 —— 运行时改写碰不到）
- 函数体里含 `F3 0F 10 81 ?? ?? ?? ?? 48 8B FA 48 8B 35`（入口未被改写时）
- 或者序言**逐字节**等于 `48 89 5C 24 08 48 89 74 24 10 57 48 83 EC 30 F3 0F 10 81`（**一个 ?? 都不能有**）

> ⚠ 别把第二条写成 `48 89 5C 24 ?? 48 89 74 24 ?? …`。带 `??` 就又接受 `0x40190` 了 ——
> 这是同一类错误犯第二次。校验用的模式宁窄勿宽：它只用来"认身份"，不承担"找位置"。

**`.pdata` 是什么、为什么可靠**：PE 的异常处理表，`RUNTIME_FUNCTION` 12 字节一项
`<BeginRVA, EndRVA, UnwindInfoRVA>`，编译器生成、按 RVA 升序、**函数体被谁改成什么样都不影响**。
`SigScan.LoadPe()` 找到 `.text` / `.pdata` 的 RVA 与长度并缓存，`FunctionOf(rva)` 二分查表。
`TryByAnchor` / `Known` / `FindAll` / `Contains` / `StartsWith` / `IsJump` / `At` 都在 `Game/SigScan.cs`。

### 3.2f ★★★ 0.8.5 定案：**运行时会改写函数开头**，磁盘字节 ≠ 活内存字节

0.8.4 装上后仍然「全部对不上」，但这次状态里打出了活内存的真实字节，问题彻底暴露：

| RVA | 磁盘 exe | 运行中的进程 |
|---|---|---|
| `0xD4860` | `48 89 5C 24 08 48 89 74 24 10` | `FF 24 25 20 28 00 40 90 90 90` |
| `0xD486A` | `57 48 83 EC 30 F3 0F 10 81 B8 17 00 00` | `FF 24 25 30 28 00 40 90 90 90 90 90 90` |
| `0x40190` | `48 89 5C 24 08 48 89 74 24 18 57 48 83 EC 30` | `FF 24 25 60 28 00 40 90 90 90 57 48 83 EC 30` |
| `0xD4877` | `48 8B FA 48 8B 35 9F 8D 82 02 48` | **一样** |

`FF 24 25 <disp32>` = `jmp qword ptr [disp32]`，槽位分别在 `0x40002820 / 0x40002830 / 0x40002860`
（同一页，间距 0x10）。**替换长度和原指令长度完全对齐**（10↔10、13↔13），所以后面所有字节的地址不变。

结论：这是**基本块被换成经指针槽的间接跳转**（运行时改写，不是插件钩子残留，重启游戏不会消失）。
它一劳永逸地解释了三件事：

1. 为什么 0.8.2 报「文件里有、活内存里没有」—— 确实没有，被换掉了。
2. 为什么 0.8.3 只能退到最宽的第 4 条特征码 —— 其余三条都含被替换区间。
3. 为什么 0.7.x 钩 `0xD486A` 能用（大腿转了 2.6°）—— 那条 jmp 仍在调用链上，游戏确实会走到它。

**能用的锚点只有不在被替换区间里的那些。** 全 .text 唯一、且文件与活内存逐字节一致的锚点是
`48 8B FA 48 8B 35 ?? ?? ?? ?? 48`（`mov rdi,rdx; mov rsi,[rip+disp32]; …`），位于 `RVA 0xD4877`。
它就是 0.8.5 的主锚点，反查出来正是 `0xD4860..0xD48CD`。

> **通用教训**：在"内存可能被运行时改写"的环境里，**绝不要用序言字节认函数**。
> 用 `.pdata` 认边界，用"中段唯一且未被改写的字节"认身份，两者分开。
> 也不要假设 `RVA = 文件偏移`（本文件的静态分析只能用来数唯一性，不能当运行时真相）。

**手动逃生门**：`/lwlite ik addr <十六进制 RVA>` —— 拆旧钩子、按这个 RVA 的 `.pdata` 函数起点重装，
不做特征校验。自动定位挑错层次时可以在游戏里逐个试（`0xD4860` / `0xD486A` / `0xD4877`），不用重新编译。
`/lwlite ik addr 0` 回到自动。

**诊断命令 `/lwlite ik sig`**：每个模式命中几处、命中在哪些 RVA、`0xD4860/0xD4877/0xD486A/0x40190`
的实际字节 + 所属函数范围 + 入口是不是跳转桩（以及槽里有啥）。

**改这一块的铁律**：只动"怎么找地址"，不要顺带动"怎么算姿势 / 怎么判定"。
0.7.1 坏在"自检依赖被检对象"，0.8.0 坏在"一次加两个改变判定输入的新东西"，0.8.1~4 坏在"用序言认函数"。
每次只动一层，逐层验证。

### 3.3 每帧顺序

```
IFramework.Update
  ├─ TrueSun.Tick(...)      // 只更新状态、按需建钩子；真正改写发生在 detour 里
  └─ FootIk.Frame(...)      // 收集角色 + 打射线 + 更新速度/坡度
        ↓ 游戏每帧调 anim.update（可能多角色多次）
     FootIk.Detour → Original → SolveAll → Solve → 写骨骼
```

gating：`IsLoggedIn && LocalPlayer != null && !BetweenAreas`；IK 另外 `!IsGPosing`。
`aloft = InFlight | Diving | Swimming`（离地时不接管主角）。

---

## 4. 编译 / 部署

```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1
```

脚本做：`dotnet build` → 按版本号快照到 `.snapshots\v<版本>` → 拷 dll 到
`%APPDATA%\XIVLauncherCN\devPlugins\LightwardenLite` → 从 csproj 现场生成 json → 5 项一致性校验。

坑：
- `build.ps1` 必须 **UTF-8 with BOM**；清单 json 必须 **无 BOM**。
- dll 被占用 = 游戏正在跑且插件已加载 → 先 `/xlplugins` 禁用。
- 换了钩子代码后如果加载报"开头和预期不符"，是**上一次的钩子没来得及还原**（崩溃/强杀），
  重启游戏即可。原版用 `HookLeftover` 处理这种情况，我们没抄，只给明确提示。

---

## 5. 下一步（按价值排序）
0. **装备反射已经在跑（0.8.13）** —— 剩下一件事：**确认回执**。
   跑 `/lwlite gear`，看三行：`refl` 那行应当写「已写入 0 → 1」；`GearRefl.Status` 要 **bit1 = 1**
   （这一帧真的为重画装备算了反射）；`GearDrawn > 0`。三个都满足才算真的通。
   若 `refl` 行显示「未写：心跳过期」→ 原版插件没在跑，这条路自动关掉了，得改走整块发布（大工程）。
   若 `Status` 的 bit2 = 1 → 反射纹理建不出来，去看 ReShade.log。

1. **IK 与阴天已定案**。0.7.2 的实测证明了三件事，别再重复怀疑：
   - 4 级回退特征码在国服 build 上命中，钩子落在 `RVA 0xD486A`（全局服是 `0xD41A0`，不同属正常）
   - 骨链 `j_asi_a → b → d → e` 正确：腿长 0.812（髋→膝 0.356 / 膝→踝 0.456）
   - 写回生效：大腿真的转了 2.6°
   `ik lift` 探针与活数值都在（§3.2d），测出手感不好就调「响应速度」与「去离群」。

2. **光照比例（让金属反光立起来）** —— 这是"体积云 / 盔甲反射"唯一不依赖 add-on 的近似路径（§3.1d）。
   先跑 `/lwlite light` 在**晴天正午 / 阴天 / 夜里**各取一组 16 个 float，对照出哪个是日光、
   哪个是环境光强度，再决定缩放哪几个、缩多少。**顺序不能反** —— 先看清楚再写就是 0.5 版烧屏的教训。

3. **太阳 / 阴影图实机确认** ——
   看 HUD 的 `指针匹配` / `改写` / 阴影图 `请求 / 实际`：
   - `改写 = 0` → +0x4F0 的偏移或 handover 钩子不对
   - 阴影图 `实际` 还是 2048×10240 → 游戏不读 size 参数，得走造纹理那条

4. **阴天抬升的强度**：默认 0.6 是估的。实机觉得阴天还是太"硬"就往上推，
   觉得阴天没层次（全平了）就往回收。这个数纯审美，没有对错。

5. **阴影图尺寸：看游戏认不认** —— 0.6.1 已做「改 size 参数」这条低风险路。
   若 HUD 显示「游戏忽略了尺寸参数」，就必须上原版那条：自己 `Device->CreateTexture2D`
   造 4 张图（`0x5100` RT + `0x5140` D16）+ `DecRef` 释放旧图 + 写 `rtm+0x430`。
   槽位：`rtm+0x120`（太阳组 4 个）、`+0x158/+0x160`（近景灯）、`+0x180/+0x188`（远景灯）、
   `+0x228/+0x230`（远处风景）。**动这块之前先把崩溃恢复流程想好。**

6. **过场动画 IK**（原版 `FootIkCut.cs` + `CutDetector.cs`）：cutscene 用另一套骨架，
   需要单独通道。**现在没做的后果**：剧情动画里我们的 IK 可能让脚抽一下。
   `CutDetector` 只有 96 行，认"切镜头"（位置跳 0.5 m / 转角 12° / FOV 1.5°），
   可以先拿它做"过场里直接把 IK 关掉"，比完整移植便宜得多。

7. **高精度地面**（原版 `WorldGround.cs` + `LampBake.cs`）：从场景烘焙地面高度，
   比逐帧射线准，但工程量大。**这是 IK 手感真正的天花板** —— 台阶边缘那点残余抖动，
   靠碰撞射线是解决不完的。

---

## 9. 发布 / 插件源（踩过的坑）

### 9.1 `repo.json` 的字段名 —— 写错不报错，只在安装时炸

Dalamud 认的是三个字段，**不是**老式的单个 `DownloadLink`：

```
DownloadLinkInstall / DownloadLinkUpdate / DownloadLinkTesting
```

写成单个 `DownloadLink` 时：插件**能正常列在列表里**（因为 Name/AssemblyVersion/Description 都对），
但点「安装」时 Dalamud 拿不到下载地址 → 直接「安装失败」，且不告诉你为什么。
这就是 0.8.15.0 第一次发布时两个源都装不上的原因。

对照样本：本机真的装得上过的原版 `FFXIV-repo.json`（`LW-src/` 下），17 个字段：

```
Author / Name / InternalName / AssemblyVersion / Punchline / Description / RepoUrl / Tags /
ApplicableVersion / DalamudApiLevel / LoadRequiredState / LoadSync / AcceptsFeedback /
DownloadLinkInstall / DownloadLinkUpdate / DownloadLinkTesting / LastUpdate
```

### 9.2 jsDelivr 的两个缓存面

- **标签地址**（`@v0.8.15.0`）不可变，缓存是好事 → 下载地址一律用标签。
- **分支地址**（`@main`）缓存约 12 小时 → `repo.json` 自己必须走分支，
  所以每次改完 `repo.json` 要清缓存：

  ```
  https://purge.jsdelivr.net/gh/MISAEKU/lwlite@main/repo.json
  ```

  不清的话 raw 是新内容、jsDelivr 还是旧的，会出现「一个地址能装一个不能装」的假象。

### 9.3 Dalamud 自己也会缓存第三方仓库的 json

改完仓库后必须：删掉那一行自定义源 → **重启游戏** → 再加回来。
光删再加不重启，Dalamud 内存里还是旧 json。

### 9.4 本机 git push 会随机 502

环境里有系统代理（`127.0.0.1:61194`，`WORKBUDDY_PROXY_SOURCE=system`），
`git push` 偶发 `CONNECT tunnel failed, response 502` 或 `schannel: server closed abruptly`。
**不是权限问题也不是仓库问题**，重试即可（同一命令第二次就好）。
验证推送结果不要用 `git fetch`（一样会挂），改用 HTTP 直接拉 raw 文件比对内容。
