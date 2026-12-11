# LightwardenLite build + install
# 用法: powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 [-NoInstall] [-Debug]
#
# 这一版脚本多干两件事，都是为了让"装进去却没加载"不再发生：
#   1. 清单 json 从 csproj 现场生成（版本号永远与 dll 一致，旧版手写 json 停在 0.1.0.0 就是踩过的坑）
#   2. 装完做一致性校验（json 的 AssemblyVersion == dll 的 FileVersion，InternalName == 文件名）
param(
    [switch]$NoInstall,
    [switch]$Debug
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$config = if ($Debug) { "Debug" } else { "Release" }
$devDir = Join-Path $env:APPDATA "XIVLauncherCN\devPlugins\LightwardenLite"

Write-Host "== build ($config) ==" -ForegroundColor Cyan
dotnet build -c $config -v q --nologo
if ($LASTEXITCODE -ne 0) { throw "build failed" }

$dll = Join-Path $root "bin\$config\LightwardenLite.dll"
if (-not (Test-Path $dll)) { throw "dll not found: $dll" }

$ver = (Get-Item $dll).VersionInfo.FileVersion
Write-Host "== artifact: $dll ($ver) ==" -ForegroundColor Cyan

# ── 快照（源码 + 二进制），按版本号留档 ──────────────────────────────
$snap = Join-Path $root ".snapshots\v$ver"
if (-not (Test-Path $snap)) {
    New-Item -ItemType Directory -Path (Join-Path $snap "src") -Force | Out-Null
    New-Item -ItemType Directory -Path (Join-Path $snap "dist") -Force | Out-Null
    Get-ChildItem $root -Filter *.cs -File | Copy-Item -Destination (Join-Path $snap "src") -Force
    foreach ($d in @("Hooks", "Render", "Windows", "Character", "Game")) {
        $p = Join-Path $root $d
        if (Test-Path $p) { Copy-Item $p -Destination (Join-Path $snap "src") -Recurse -Force }
    }
    Copy-Item $dll -Destination (Join-Path $snap "dist") -Force
    Copy-Item (Join-Path $root "LwPlugin.csproj") -Destination $snap -Force
    Write-Host "== snapshot: $snap ==" -ForegroundColor Cyan
}

if ($NoInstall) { Write-Host "== install skipped ==" -ForegroundColor Yellow; return }

# ── 部署 ────────────────────────────────────────────────────────────
Write-Host "== install -> $devDir ==" -ForegroundColor Cyan
if (-not (Test-Path $devDir)) { New-Item -ItemType Directory -Path $devDir -Force | Out-Null }

try {
    Copy-Item $dll -Destination (Join-Path $devDir "LightwardenLite.dll") -Force
} catch {
    Write-Host "!! dll 被占用：游戏正在运行且插件已加载。先 /xlplugins 禁用，或退出游戏再跑。" -ForegroundColor Red
    throw
}

# ── 清单：从 csproj 读元数据现场生成，版本号与 dll 完全一致 ────────────
[xml]$proj = Get-Content (Join-Path $root "LwPlugin.csproj") -Encoding UTF8
$pg = $proj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1
$manifest = [ordered]@{
    Author                = "S.Ae"
    Name                  = "Lightwarden Lite"
    Punchline             = "真实太阳方向 + 足部 IK：按 Lightwarden 插件源码重写，只写游戏自己的状态"
    Description           = "按 Lightwarden 的 Dalamud 插件源码（AGPL v3）重做两个功能：① 真实太阳方向——钩游戏的环境交接函数，把光照方向改写成指向天空中看得见的太阳，于是阴影终于跟着太阳走、斜阳下有长影子；② 足部 IK——在游戏 anim.update 钩子里做两骨解析解，脚踩在台阶、斜坡、楼梯上。只读写游戏自己的状态，不接管任何像素，也不依赖 ReShade。"
    Changelog             = "$ver 水面（反射开关 + 三个数值）。和装备反射同一块大结构：ReflWater 是一位，原版每帧把整块写成合法状态，我们只翻这一位；打开后 add-on 接手的才是真的水面反射，关着的时候水面只有游戏自己那点倒影。另外给了三个数值（粗糙度 / 清晰度 / 波纹）和一把「接管水面数值」的钥匙 —— 默认关，因为这三个数原版每帧也在写（就是你原版里保存的那套，这台机器上是 粗糙 0.0 / 清晰 200 / 波纹 1.5），两边都写就是两个作者抢同一份参数。打开接管后由我们写，清晰度用对数滑杆（1~2000 线性滑杆前 90% 行程几乎没变化）。顺带纠正一条错结论：之前把原版源码里「add-on 0.70 会在插件的 2976 字节之后写 CPU 时间」读成了「插件只写前 2976 字节」—— 实际按偏移表，插件写的字段一直排到 3836（潮湿地面 3472、雨波纹 3496、水面 flags 2972 都在 2976 之后），add-on 的回执是散落在同一段里的若干字段，不是一段连续区域。视图已从 2976 开到整块 3840，否则读到的潮湿地面永远是 0。平面反射（Planar）**没接**：它在 planarFlags 里是十几个子位拼出来的一个字，只翻 bit0 会得到原版不会产生的组合，宁可不动。新增 /lwlite water 诊断与 /lwlite water refl|take on|off、rough|sharp|ripple 数值命令。配置迁移到 v11。"
    InternalName          = "LightwardenLite"
    AssemblyVersion       = "$ver"
    ApplicableVersion     = "any"
    MinimumDalamudVersion = "15.0.0.0"
    DalamudApiLevel       = 15
    Tags                  = @("lighting", "graphics")
    CategoryTags          = @("other")
    RepoUrl               = ""
    IsHide                = $false
    LoadRequiredState     = 0
    LoadSync              = $false
    LoadPriority          = 0
    CanUnloadAsync        = $false
    SupportsProfiles      = $false
    ImageUrls             = @()
    IconUrl               = ""
}
$jsonPath = Join-Path $devDir "LightwardenLite.json"
# 不写 BOM：JSON 规范不允许 BOM，虽然 .NET 读时会剥掉，但保持与原文件一致最稳
$json = $manifest | ConvertTo-Json -Depth 4
[System.IO.File]::WriteAllText($jsonPath, $json, (New-Object System.Text.UTF8Encoding($false)))
Write-Host "== manifest 已生成: $jsonPath (AssemblyVersion=$ver) ==" -ForegroundColor Cyan

# ── 一致性校验（不看这一行就等于没装） ──────────────────────────────
$installed = Join-Path $devDir "LightwardenLite.dll"
$checks = @()
$checks += @{ Name = "dll 存在"; Ok = (Test-Path $installed) }
$checks += @{ Name = "json 存在"; Ok = (Test-Path $jsonPath) }
$j = Get-Content $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
$checks += @{ Name = "版本一致 ($($j.AssemblyVersion) == $((Get-Item $installed).VersionInfo.FileVersion))"; Ok = ($j.AssemblyVersion -eq (Get-Item $installed).VersionInfo.FileVersion) }
$checks += @{ Name = "InternalName 与 dll 同名"; Ok = ($j.InternalName -eq "LightwardenLite") }
$checks += @{ Name = "ApiLevel=15"; Ok = ($j.DalamudApiLevel -eq 15) }

$fail = 0
foreach ($c in $checks) {
    if ($c.Ok) { Write-Host ("  [OK]   " + $c.Name) -ForegroundColor Green }
    else { Write-Host ("  [FAIL] " + $c.Name) -ForegroundColor Red; $fail++ }
}

Get-Item $installed | Select-Object Length, LastWriteTime | Format-List

if ($fail -gt 0) { throw "部署校验失败 $fail 项，插件大概不会被加载" }
Write-Host "== done. 游戏里 /xlplugins -> 开发版：禁用再启用（或重启游戏） ==" -ForegroundColor Cyan
