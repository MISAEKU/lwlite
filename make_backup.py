# 建回退点：把与 Lightwarden / ReShade 有关的一切可配置状态复制到一个时间戳目录。
# 只复制配置与二进制，不复制 reshade-shaders（几百 MB，我们不会改它），只留清单+哈希。
import os, shutil, hashlib, json, datetime

STAMP = "2026-12-12_0500_before-clouds"
ROOT = r"C:\Users\26256\Documents\deepseek-harness\default-workspace\LwPlugin\.backups"
DST = os.path.join(ROOT, STAMP)

GAME = r"D:\FF14\最终幻想XIV\game"
APPD = os.path.join(os.environ["APPDATA"], "XIVLauncherCN")
WS = r"C:\Users\26256\Documents\deepseek-harness\default-workspace\LwPlugin"

copied = []
skipped = []


def sha(p):
    h = hashlib.sha256()
    with open(p, "rb") as f:
        for b in iter(lambda: f.read(1 << 20), b""):
            h.update(b)
    return h.hexdigest()


def put(src, sub, name=None):
    if not os.path.exists(src):
        skipped.append(src)
        return
    out_dir = os.path.join(DST, sub)
    os.makedirs(out_dir, exist_ok=True)
    out = os.path.join(out_dir, name or os.path.basename(src))
    if os.path.isdir(src):
        if os.path.exists(out):
            shutil.rmtree(out)
        shutil.copytree(src, out)
        n = sum(len(f) for _, _, f in os.walk(out))
        copied.append((out, "%d 个文件" % n))
    else:
        shutil.copy2(src, out)
        copied.append((out, "%d 字节  sha256=%s" % (os.path.getsize(out), sha(out)[:16])))


if os.path.exists(DST):
    shutil.rmtree(DST)
os.makedirs(DST, exist_ok=True)

# ── 1. 游戏目录根下的一切 ini / 着色器头 / add-on 本体 ─────────────────
for f in sorted(os.listdir(GAME)):
    p = os.path.join(GAME, f)
    if not os.path.isfile(p):
        continue
    low = f.lower()
    if low.endswith((".ini", ".addon64", ".addon32", ".fxh", ".log")):
        put(p, "game")
    elif low.endswith(".dll") and ("xinput" in low or "dxgi" in low or "d3d11" in low or "reshade" in low):
        put(p, "game")

# ── 2. 预设目录 ────────────────────────────────────────────────
put(os.path.join(GAME, "reshade-presets"), "game/reshade-presets")

# ── 3. reshade-shaders：只留清单（不复制内容） ────────────────────────
sh_dir = os.path.join(GAME, "reshade-shaders")
manifest = []
if os.path.isdir(sh_dir):
    for r, ds, fs in os.walk(sh_dir):
        for f in fs:
            p = os.path.join(r, f)
            try:
                manifest.append({"path": os.path.relpath(p, GAME), "size": os.path.getsize(p)})
            except OSError:
                pass
with open(os.path.join(DST, "reshade-shaders-manifest.json"), "w", encoding="utf-8") as fp:
    json.dump({"count": len(manifest), "files": manifest}, fp, ensure_ascii=False, indent=1)

# ── 4. Dalamud 配置 ───────────────────────────────────────────
for f in ("dalamudConfig.json", "dalamudUI.ini", "launcherConfigV3.json"):
    put(os.path.join(APPD, f), "dalamud")

for name in ("Lightwarden", "LightwardenLite"):
    put(os.path.join(APPD, "pluginConfigs", name), "dalamud/pluginConfigs/" + name)

# 原版插件的清单（只要 json，不要 dll）
orig = os.path.join(APPD, "installedPlugins", "Lightwarden")
if os.path.isdir(orig):
    for f in os.listdir(orig):
        if f.lower().endswith(".json"):
            put(os.path.join(orig, f), "dalamud/installedPlugins-Lightwarden")

# ── 5. 我们自己的插件（当前可用的那个） ────────────────────────────
put(os.path.join(APPD, "devPlugins", "LightwardenLite"), "lwlite/devPlugins")
for d in ("Character", "Game", "Windows"):
    put(os.path.join(WS, d), "lwlite/src/" + d)
for f in ("Plugin.cs", "Configuration.cs", "Report.cs", "Diag.cs", "LwPlugin.csproj", "build.ps1", "HANDOFF.md"):
    put(os.path.join(WS, f), "lwlite/src")
put(os.path.join(WS, ".snapshots", "v0.8.6.0"), "lwlite/snapshot-v0.8.6.0")

# ── 6. 说明 ──────────────────────────────────────────────────
lines = [
    "# 回退点：%s" % STAMP,
    "",
    "建立时间：%s" % datetime.datetime.now().strftime("%Y-%m-%d %H:%M:%S"),
    "",
    "## 这个目录是干什么的",
    "",
    "在开始往 `Local\\Lightwarden.Atmos.v1` 写云参数之前，把**当时一切可配置状态**存了一份。",
    "如果新版本把 ReShade add-on 弄出异常（画面花、崩游戏、云变成噪点），按下面对应关系盖回去即可。",
    "",
    "## 目录对应关系",
    "",
    "| 备份里的路径 | 原位置 |",
    "|---|---|",
    "| `game/` | `D:\\FF14\\最终幻想XIV\\game\\`（只含 ini / addon / fxh / 日志，不含 sqpack 与 reshade-shaders 内容） |",
    "| `game/reshade-presets/` | 同上 `reshade-presets\\` |",
    "| `reshade-shaders-manifest.json` | `reshade-shaders\\` 的文件清单（只有名字和大小，用于核对有没有被改） |",
    "| `dalamud/` | `%APPDATA%\\XIVLauncherCN\\` 下的配置 |",
    "| `dalamud/pluginConfigs/Lightwarden` | 原版插件的配置（如果存在） |",
    "| `dalamud/installedPlugins-Lightwarden/` | 原版插件的清单 json（证明它装着 1.208.1） |",
    "| `lwlite/devPlugins/LightwardenLite/` | 部署在游戏里的 Lite 0.8.6.0 |",
    "| `lwlite/src/` | 0.8.6.0 的源码 |",
    "| `lwlite/snapshot-v0.8.6.0/` | build.ps1 生成的完整快照 |",
    "",
    "## 怎么退回去",
    "",
    "```powershell",
    "# 1) 退回游戏侧的 ReShade / add-on 配置（先退出游戏）",
    'Copy-Item "<这个目录>\\game\\*" "D:\\FF14\\最终幻想XIV\\game\\" -Force',
    "",
    "# 2) 退回 Lite 插件（或直接用 .snapshots\\v0.8.1.0）",
    'Copy-Item "<这个目录>\\lwlite\\devPlugins\\LightwardenLite\\*" "$env:APPDATA\\XIVLauncherCN\\devPlugins\\LightwardenLite\\" -Force',
    "```",
    "",
    "源码层面更省事：`LwPlugin\\.snapshots\\v0.8.6.0\\` 里是能编译的完整源码，",
    "`Copy-Item .snapshots\\v0.8.6.0\\src\\* .\\ -Recurse -Force` 再跑 `build.ps1` 就回到 0.8.6.0。",
    "",
    "## 复制了哪些（%d 项）" % len(copied),
    "",
]
for p, info in copied:
    lines.append("- `%s`  %s" % (os.path.relpath(p, DST), info))
if skipped:
    lines += ["", "## 不存在的（跳过）", ""]
    lines += ["- `%s`" % s for s in skipped]

with open(os.path.join(DST, "RESTORE.md"), "w", encoding="utf-8") as fp:
    fp.write("\n".join(lines))

print("回退点已建立：", DST)
print("复制了 %d 项，跳过 %d 项" % (len(copied), len(skipped)))
for p, info in copied:
    print("  ", os.path.relpath(p, DST), "->", info)
for s in skipped:
    print("   [跳过]", s)
