# 验证"锚点 -> .pdata -> 函数起点"这条定位链在真实 exe 上是否唯一可靠
import struct

EXE = r"D:\FF14\最终幻想XIV\game\ffxiv_dx11.exe"
data = open(EXE, "rb").read()

e = struct.unpack_from("<I", data, 0x3C)[0]
coff = e + 4
nsec = struct.unpack_from("<H", data, coff + 2)[0]
optsz = struct.unpack_from("<H", data, coff + 16)[0]
opt = coff + 20
sec = opt + optsz
S = {}
for i in range(nsec):
    o = sec + i * 40
    name = data[o:o + 8].rstrip(b"\0").decode("latin1")
    vs, va, rs, ra = struct.unpack_from("<IIII", data, o + 8)
    S[name] = (va, vs, ra, rs)

txtva, txtvs, txra, txrs = S[".text"]
pva, pvs, pra, prs = S[".pdata"]

ents = []
for i in range(pvs // 12):
    b, en, uw = struct.unpack_from("<III", data, pra + i * 12)
    if b:
        ents.append((b, en))
ents.sort()

def containing(rva):
    lo, hi, best = 0, len(ents) - 1, None
    while lo <= hi:
        mid = (lo + hi) // 2
        b, en = ents[mid]
        if rva < b: hi = mid - 1
        elif rva >= en: lo = mid + 1
        else:
            best = ents[mid]; break
    return best

def hexat(rva, cnt=32):
    off = txra + (rva - txtva)
    return " ".join("%02X" % x for x in data[off:off + cnt])

def scan(pat):
    """pat 里 ?? 当通配"""
    parts = pat.split()
    bys = [None if p == "??" else int(p, 16) for p in parts]
    fixed = [(i, b) for i, b in enumerate(bys) if b is not None]
    first_i, first_b = fixed[0]
    out = []
    start = txra
    end = txra + txtvs
    pos = start
    while True:
        i = data.find(bytes([first_b]), pos, end)
        if i < 0: break
        base = i - first_i
        ok = True
        for k, b in fixed:
            if data[base + k] != b: ok = False; break
        if ok:
            out.append(txtva + (base - txra))
        pos = i + 1
    return out

ANCHOR = "F3 0F 10 81 ?? ?? ?? ?? 48 8B FA"
hits = scan(ANCHOR)
print("锚点 %s" % ANCHOR)
print("命中 %d 处\n" % len(hits))
seen = set()
for h in hits:
    r = containing(h)
    if r is None:
        print("  0x%-8X -> 不在 .pdata" % h)
        continue
    key = (r[0], r[1])
    if key in seen:
        print("  0x%-8X -> 函数 0x%X..0x%X （重复）" % (h, r[0], r[1]))
        continue
    seen.add(key)
    print("  0x%-8X -> 函数 0x%X..0x%X（长 0x%X）" % (h, r[0], r[1], r[1] - r[0]))
    print("      开头: %s" % hexat(r[0], 24))

print("\n--- 参考 ---")
for rva in (0xD4860, 0xD486A, 0x40190):
    r = containing(rva)
    print("RVA 0x%-8X %s" % (rva, "不在 .pdata" if r is None else "函数 0x%X..0x%X" % (r[0], r[1])))
    print("   %s" % hexat(rva, 24))
