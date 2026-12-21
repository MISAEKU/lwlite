# lwlite + Slk build + install + package
# 用法: powershell -NoProfile -ExecutionPolicy Bypass -File .\build.ps1 [-NoInstall] [-Debug] [-Package]
#
# 仓库里有两个独立插件：
#   lwlite  (LwPlugin.csproj,  AssemblyName=LightwardenLite) —— 真实太阳方向 + 阴影图尺寸
#   Slk     (Slk\Slk.csproj,   AssemblyName=Slk)            —— 足部 IK（原 lwlite 的 IK 部分）+ 实时调参
# 脚本一次把两个都构建、留快照、部署到 devPlugins、生成清单并校验；
# 加 -Package 还会重打 dist\*.zip 并更新 repo.json。
param(
    [switch]$NoInstall,
    [switch]$Debug,
    [switch]$Package
)

$ErrorActionPreference = "Stop"
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
Set-Location $root

$config = if ($Debug) { "Debug" } else { "Release" }
$devRoot = Join-Path $env:APPDATA "XIVLauncherCN\devPlugins"

$plugins = @(
    @{
        Id = "LightwardenLite"; Name = "lwlite"; Proj = "LwPlugin.csproj"; Dll = "LightwardenLite.dll"
        BuildDir = "bin\$config"; SnapPrefix = "v"; SrcDirs = @("Game", "Windows")
        Punchline = "True sun direction and sun shadow map size, with per-setting hints, reset buttons and named presets. No add-on required."
        Description = "lwlite: true sun direction (with overcast/dusk lift) and sun shadow map size. Writes only game state, no add-on, no pixels. Foot IK moved to the standalone Slk plugin; step smoothing removed."
        Changelog = "0.10.1.0 Every setting now carries a plain-language hint (what it affects, what bigger/smaller does) and a per-setting reset button, and named presets can be saved, applied and deleted. 0.10.0.0 Split: foot IK moved out into the standalone Slk plugin; step smoothing removed. lwlite now keeps only true sun direction and sun shadow map size. Config v16."
        Tags = @("lighting", "graphics")
    },
    @{
        Id = "Slk"; Name = "Slk"; Proj = "Slk\Slk.csproj"; Dll = "Slk.dll"
        BuildDir = "Slk\bin\$config"; SnapPrefix = "Slk-v"; SrcDirs = @("Character", "Game", "Windows")
        Punchline = "Foot IK split out of lwlite, with Kinesis stair-foot layer (visual model treads), slope/uphill/rope-ring fixes, stand-still tread drop and a live developer tuning panel."
        Description = "Slk: standalone foot IK (split from lwlite): local pose write-back, same-frame pelvis drop, ankle correction spring, analytic 2-bone leg IK and exact collision mesh. Developer build with a live-tunable parameter panel (/slk)."
        Changelog = "0.10.6.0 Standing still on a visual model tread inside a staircase (collision ramp floats above the tread) now lowers the pelvis like walking does, so the legs can reach the tread instead of being clamped at the ramp height. 0.10.5.0 Stable model ground: cache baked GroundPieces per model+pose so parts entering/leaving the 4 m reach (other characters moving) reuse them instead of rebuilding; unread parts now block only inside their own world AABB and only when their height range overlaps the foot query (elevated props no longer hide the ground); standing model-hold extended to 2.5 s (released if body height changes) so transient model dropouts no longer snap feet back to the collision plane. 0.10.4.0: uphill airborne fix, model slope pitch, raw-pad grounded, stand-still median filter, sticky model source."
        Tags = @("graphics", "other")
    }
)

# ── 构建 ────────────────────────────────────────────────────────────
foreach ($p in $plugins) {
    Write-Host "== build $($p.Name) ($config) ==" -ForegroundColor Cyan
    dotnet build $p.Proj -c $config -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "build failed: $($p.Name)" }
}

# ── 元数据：版本号直接从 dll 读 ─────────────────────────────────────
foreach ($p in $plugins) {
    $dll = Join-Path $root (Join-Path $p.BuildDir $p.Dll)
    if (-not (Test-Path $dll)) { throw "dll not found: $dll" }
    $p.DllPath = $dll
    $p.Ver = (Get-Item $dll).VersionInfo.FileVersion
    Write-Host "== artifact: $dll ($($p.Ver)) ==" -ForegroundColor Cyan
}

# ── 快照（源码 + 二进制），按版本号留档 ──────────────────────────────
if (-not $NoInstall) {
    foreach ($p in $plugins) {
        $snap = Join-Path $root ".snapshots\$($p.SnapPrefix)$($p.Ver)"
        if (Test-Path $snap) { continue }
        $srcOut = Join-Path $snap "src"
        $distOut = Join-Path $snap "dist"
        New-Item -ItemType Directory -Path $srcOut -Force | Out-Null
        New-Item -ItemType Directory -Path $distOut -Force | Out-Null
        if ($p.Id -eq "Slk") {
            Get-ChildItem (Join-Path $root "Slk") -Filter *.cs -File | Copy-Item -Destination $srcOut -Force
            Copy-Item (Join-Path $root "Slk\Slk.csproj") -Destination $snap -Force
            foreach ($d in $p.SrcDirs) {
                $sub = Join-Path $root "Slk\$d"
                if (Test-Path $sub) { Copy-Item $sub -Destination $srcOut -Recurse -Force }
            }
        } else {
            Get-ChildItem $root -Filter *.cs -File | Copy-Item -Destination $srcOut -Force
            Copy-Item (Join-Path $root "LwPlugin.csproj") -Destination $snap -Force
            foreach ($d in $p.SrcDirs) {
                $sub = Join-Path $root $d
                if (Test-Path $sub) { Copy-Item $sub -Destination $srcOut -Recurse -Force }
            }
        }
        Copy-Item $p.DllPath -Destination $distOut -Force
        Write-Host "== snapshot: $snap ==" -ForegroundColor Cyan
    }
}

# ── 部署 + 清单 + 校验 ──────────────────────────────────────────────
if (-not $NoInstall) {
    foreach ($p in $plugins) {
        $devDir = Join-Path $devRoot $p.Id
        Write-Host "== install $($p.Name) -> $devDir ==" -ForegroundColor Cyan
        if (-not (Test-Path $devDir)) { New-Item -ItemType Directory -Path $devDir -Force | Out-Null }

        try {
            Copy-Item $p.DllPath -Destination (Join-Path $devDir $p.Dll) -Force
        } catch {
            Write-Host "!! dll 被占用：游戏正在运行且插件已加载。先 /xlplugins 禁用，或退出游戏再跑。" -ForegroundColor Red
            throw
        }

        $manifest = [ordered]@{
            Author                = "S.Ae"
            Name                  = $p.Name
            Punchline             = $p.Punchline
            Description           = $p.Description
            Changelog             = $p.Changelog
            InternalName          = $p.Id
            AssemblyVersion       = "$($p.Ver)"
            ApplicableVersion     = "any"
            MinimumDalamudVersion = "15.0.0.0"
            DalamudApiLevel       = 15
            Tags                  = $p.Tags
            CategoryTags          = @("other")
            RepoUrl               = "https://github.com/MISAEKU/lwlite"
            IsHide                = $false
            LoadRequiredState     = 0
            LoadSync              = $false
            LoadPriority          = 0
            CanUnloadAsync        = $false
            SupportsProfiles      = $false
            ImageUrls             = @()
            IconUrl               = ""
        }
        $jsonPath = Join-Path $devDir "$($p.Id).json"
        $json = $manifest | ConvertTo-Json -Depth 4
        [System.IO.File]::WriteAllText($jsonPath, $json, (New-Object System.Text.UTF8Encoding($false)))
        Write-Host "== manifest 已生成: $jsonPath (AssemblyVersion=$($p.Ver)) ==" -ForegroundColor Cyan

        $installed = Join-Path $devDir $p.Dll
        $checks = @()
        $checks += @{ Name = "dll 存在"; Ok = (Test-Path $installed) }
        $checks += @{ Name = "json 存在"; Ok = (Test-Path $jsonPath) }
        $j = Get-Content $jsonPath -Raw -Encoding UTF8 | ConvertFrom-Json
        $checks += @{ Name = "版本一致 ($($j.AssemblyVersion) == $((Get-Item $installed).VersionInfo.FileVersion))"; Ok = ($j.AssemblyVersion -eq (Get-Item $installed).VersionInfo.FileVersion) }
        $checks += @{ Name = "InternalName 与 dll 同名"; Ok = ($j.InternalName -eq $p.Id) }
        $checks += @{ Name = "ApiLevel=15"; Ok = ($j.DalamudApiLevel -eq 15) }

        $fail = 0
        foreach ($c in $checks) {
            if ($c.Ok) { Write-Host ("  [OK]   " + $c.Name) -ForegroundColor Green }
            else { Write-Host ("  [FAIL] " + $c.Name) -ForegroundColor Red; $fail++ }
        }
        if ($fail -gt 0) { throw "部署校验失败 $fail 项: $($p.Id)" }
        Get-Item $installed | Select-Object Length, LastWriteTime | Format-List
    }
    Write-Host "== done. 游戏里 /xlplugins 分别重新启用 lwlite 与 Slk（或重启游戏） ==" -ForegroundColor Cyan
}

# ── 打包 dist + repo.json（发版用） ─────────────────────────────────
if ($Package) {
    $dist = Join-Path $root "dist"
    if (-not (Test-Path $dist)) { New-Item -ItemType Directory -Path $dist -Force | Out-Null }
    $entries = @()
    $stamp = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds()
    foreach ($p in $plugins) {
        $ver = $p.Ver
        $tag = "v$ver"
        $stage = Join-Path $env:TEMP "lwlite_pkg_$($p.Id)"
        if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
        New-Item -ItemType Directory -Path $stage -Force | Out-Null

        $devJson = Join-Path (Join-Path $devRoot $p.Id) "$($p.Id).json"
        if (-not (Test-Path $devJson)) { throw "manifest missing (run without -NoInstall first): $devJson" }
        Copy-Item $p.DllPath -Destination (Join-Path $stage $p.Dll) -Force
        Copy-Item $devJson -Destination (Join-Path $stage "$($p.Id).json") -Force

        $zip = Join-Path $dist "$($p.Id).zip"
        if (Test-Path $zip) { Remove-Item $zip -Force }
        Compress-Archive -Path (Join-Path $stage "*") -DestinationPath $zip -Force
        Write-Host "== packaged: $zip ==" -ForegroundColor Cyan

        $url = "https://cdn.jsdelivr.net/gh/MISAEKU/lwlite@$tag/dist/$($p.Id).zip"
        $entries += [ordered]@{
            Author             = "S.Ae"
            Name               = $p.Name
            InternalName       = $p.Id
            AssemblyVersion    = "$ver"
            Punchline          = $p.Punchline
            Description        = $p.Description
            Changelog          = $p.Changelog
            RepoUrl            = "https://github.com/MISAEKU/lwlite"
            Tags               = $p.Tags
            ApplicableVersion  = "any"
            DalamudApiLevel    = 15
            LoadRequiredState  = 0
            LoadSync           = $false
            AcceptsFeedback    = $false
            DownloadLinkInstall = $url
            DownloadLinkUpdate  = $url
            DownloadLinkTesting = $url
            LastUpdate         = $stamp
        }
    }
    $repoJson = $entries | ConvertTo-Json -Depth 5
    [System.IO.File]::WriteAllText((Join-Path $root "repo.json"), $repoJson, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "== repo.json updated ==" -ForegroundColor Cyan
}
