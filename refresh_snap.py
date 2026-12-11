"""重刷某个版本快照的源码与 dist。

build.ps1 只在**第一次**见到某版本号时建快照，之后同一版本再改代码就不会更新，
于是快照里的 src 会落后于 dll。这个脚本按 csproj 的当前版本号把两者对齐。

用法：python refresh_snap.py            # 版本号从 LwPlugin.csproj 读
      python refresh_snap.py 0.8.9.0    # 显式指定（谨慎：会用当前源码覆盖那版 src）
"""
import os, re, shutil, sys

root = r"C:\Users\26256\Documents\deepseek-harness\default-workspace\LwPlugin"

if len(sys.argv) > 1:
    ver = sys.argv[1]
else:
    with open(os.path.join(root, "LwPlugin.csproj"), encoding="utf-8-sig") as f:
        ver = re.search(r"<Version>([^<]+)</Version>", f.read()).group(1)

snaproot = os.path.join(root, ".snapshots", "v" + ver)
snap = os.path.join(snaproot, "src")
if not os.path.isdir(snap):
    raise SystemExit("no snapshot dir: " + snap)

for name in os.listdir(root):
    if name.endswith(".cs"):
        shutil.copy2(os.path.join(root, name), os.path.join(snap, name))
for d in ("Game", "Character", "Hooks", "Render", "Windows"):
    src = os.path.join(root, d)
    dst = os.path.join(snap, d)
    if not os.path.isdir(src):
        continue
    if os.path.isdir(dst):
        shutil.rmtree(dst)
    shutil.copytree(src, dst)
shutil.copy2(os.path.join(root, "LwPlugin.csproj"), os.path.join(snaproot, "LwPlugin.csproj"))

n = 0
for dirpath, _, files in os.walk(snap):
    n += sum(1 for f in files if f.endswith(".cs"))
print("snapshot v%s refreshed, %d .cs files" % (ver, n))

dist = os.path.join(snaproot, "dist")
if os.path.isdir(dist):
    shutil.copy2(os.path.join(root, "bin", "Release", "LightwardenLite.dll"),
                 os.path.join(dist, "LightwardenLite.dll"))
    print("dist refreshed:", os.listdir(dist))
