# 静态扫 ffxiv_dx11.exe：确认那几条 anim.update 特征码到底在不在文件里，在的话 RVA 是多少。
# 不需要反汇编器 —— 只做字节模式搜索 + 最小 PE 解析。
import struct, sys, json

EXE = r"D:\FF14\最终幻想XIV\game\ffxiv_dx11.exe"


def load(path):
    with open(path, "rb") as f:
        return f.read()


def sections(data):
    e_lfanew = struct.unpack_from("<I", data, 0x3C)[0]
    assert data[e_lfanew:e_lfanew + 4] == b"PE\0\0", "不是 PE"
    coff = e_lfanew + 4
    nsec = struct.unpack_from("<H", data, coff + 2)[0]
    opt_size = struct.unpack_from("<H", data, coff + 16)[0]
    opt = coff + 20
    magic = struct.unpack_from("<H", data, opt)[0]
    image_base = struct.unpack_from("<Q", data, opt + 24)[0] if magic == 0x20B else struct.unpack_from("<I", data, opt + 28)[0]
    sec = opt + opt_size
    out = []
    for i in range(nsec):
        off = sec + i * 40
        name = data[off:off + 8].rstrip(b"\0").decode("latin1")
        vsize, vaddr, rsize, raddr = struct.unpack_from("<IIII", data, off + 8)
        chars = struct.unpack_from("<I", data, off + 36)[0]
        out.append(dict(name=name, va=vaddr, vsize=vsize, raw=raddr, rsize=rsize,
                        exec=bool(chars & 0x20000000)))
    return image_base, out


def pat(s):
    """'48 89 ?? ..' -> (bytes, mask)  mask[i]=True 表示该字节必须相等"""
    b, m = [], []
    for t in s.split():
        if t in ("??", "?"):
            b.append(0)
            m.append(False)
        else:
            b.append(int(t, 16))
            m.append(True)
    return bytes(b), m


def find(data, secs, p):
    pb, pm = pat(p)
    n = len(pb)
    hits = []
    for s in secs:
        if not s["exec"]:
            continue
        blob = data[s["raw"]:s["raw"] + s["rsize"]]
        start = 0
        while True:
            i = blob.find(pb[:1], start)          # 先用首字节过滤
            if i < 0:
                break
            start = i + 1
            ok = True
            for k in range(1, n):
                if pm[k] and blob[i + k] != pb[k]:
                    ok = False
                    break
            if ok:
                hits.append((s["name"], s["va"] + i))
    return hits


data = load(EXE)
base, secs = sections(data)
print("ImageBase = 0x%X" % base)
for s in secs:
    print("  %-8s va=0x%08X vsize=0x%06X raw=0x%08X rsize=0x%06X %s"
          % (s["name"], s["va"], s["vsize"], s["raw"], s["rsize"], "EXEC" if s["exec"] else ""))
print()

SIGS = {
    "① 原版那条（最严）": "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA",
    "② 去掉尾巴":         "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ??",
    "③ 只剩中段":         "57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ?? 48 8B FA",
    "④ 只要开场":         "48 89 5C 24 ?? 48 89 74 24 ?? 57 48 83 EC 30",
    "★ 核心锚点 movss+mov rdi,rdx": "F3 0F 10 81 ?? ?? ?? ?? 48 8B FA",
    "★ push rdi; sub rsp,30; movss": "57 48 83 EC 30 F3 0F 10 81 ?? ?? ?? ??",
}

for name, p in SIGS.items():
    h = find(data, secs, p)
    print("%-28s 命中 %d 处" % (name, len(h)))
    for sec, rva in h[:12]:
        print("      RVA 0x%X  (段 %s)" % (rva, sec))
    if len(h) > 12:
        print("      …还有 %d 处" % (len(h) - 12))
    print()

print("旧版报告里工作过的 RVA = 0xD486A")
