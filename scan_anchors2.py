# 找"函数中段、全 .text 唯一"的 18 字节窗口（用 bytes.count，C 实现，够快）
import struct

EXE = r"D:\FF14\最终幻想XIV\game\ffxiv_dx11.exe"
d = open(EXE, "rb").read()
e = struct.unpack_from("<I", d, 0x3C)[0]
coff = e + 4
nsec = struct.unpack_from("<H", d, coff + 2)[0]
optsz = struct.unpack_from("<H", d, coff + 16)[0]
sec = coff + 20 + optsz
S = {}
for i in range(nsec):
    o = sec + i * 40
    nm = d[o:o + 8].rstrip(b"\0").decode("latin1")
    vs, va, rs, ra = struct.unpack_from("<IIII", d, o + 8)
    S[nm] = (va, vs, ra, rs)

txtva, txtvs, txra, _ = S[".text"]
txt = d[txra:txra + txtvs]
pva, pvs, pra, _ = S[".pdata"]
ents = []
for i in range(pvs // 12):
    b, en, uw = struct.unpack_from("<III", d, pra + i * 12)
    if b:
        ents.append((b, en))
ents.sort()


def containing(rva):
    lo, hi, best = 0, len(ents) - 1, None
    while lo <= hi:
        m = (lo + hi) // 2
        b, en = ents[m]
        if rva < b:
            hi = m - 1
        elif rva >= en:
            lo = m + 1
        else:
            best = ents[m]
            break
    return best


def body(rva, size):
    off = txra + (rva - txtva)
    return d[off:off + size]


def scan(p):
    b = [None if x == "??" else int(x, 16) for x in p.split()]
    n = len(b)
    fix = [(i, v) for i, v in enumerate(b) if v is not None]
    fi, fb = fix[0]
    out = []
    pos = 0
    while True:
        i = txt.find(bytes([fb]), pos)
        if i < 0:
            break
        base = i - fi
        if base >= 0 and base + n <= len(txt) and all(txt[base + k] == v for k, v in fix):
            out.append(txtva + base)
        pos = i + 1
    return out


def hexs(bs):
    return " ".join("%02X" % x for x in bs)


HANDOVER = ("48 8B C4 48 89 58 10 48 89 70 18 48 89 78 20 55 41 54 41 55 41 56 41 57 "
            "48 8D A8 F8 FE FF FF 48 81 EC E0 01 00 00 0F 29 70 C8 0F 29 78 B8")
INIT = ("48 89 5C 24 10 48 89 6C 24 18 48 89 74 24 20 57 41 54 41 55 41 56 41 57 "
        "48 81 EC B0 00 00 00 48 8B 05 ?? ?? ?? ?? 48 33 C4 48 89 84 24 A0 00 00 00 48 8B 02")

for name, pat in (("env.handover", HANDOVER), ("shadowmap.init", INIT)):
    print("=" * 72)
    hits = scan(pat)
    print("%s  命中 %d 处 %s" % (name, len(hits), ["0x%X" % x for x in hits]))
    if not hits:
        continue
    r = containing(hits[0])
    if not r:
        print("  不在 .pdata")
        continue
    blen = r[1] - r[0]
    print("  函数 0x%X..0x%X（长 0x%X）" % (r[0], r[1], blen))
    b = body(r[0], blen)
    print("  开头 40: %s" % hexs(b[:40]))
    win = 18
    cands = []
    for off in range(win, blen - win, 1):
        w = b[off:off + win]
        if w.count(0) > 7:
            continue
        if txt.count(w) != 1:
            continue
        # 跳过离函数开头太近的（那一段最可能被改写）
        if off < 0x20:
            continue
        cands.append(off)
    print("  唯一窗口数 %d，前几个偏移：%s" % (len(cands), ["0x%X" % c for c in cands[:20]]))
    for off in cands[:4]:
        print("    +0x%-5X %s" % (off, hexs(b[off:off + 18])))
