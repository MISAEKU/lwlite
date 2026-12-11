# 用 .pdata（RUNTIME_FUNCTION 表）反查某个 RVA 属于哪个函数，取出它的精确起止。
# 这样就不依赖函数序言字节 —— 序言被别人的钩子改掉了也照样能定位。
import struct

EXE = r"D:\FF14\最终幻想XIV\game\ffxiv_dx11.exe"
data = open(EXE, "rb").read()

e = struct.unpack_from("<I", data, 0x3C)[0]
coff = e + 4
nsec = struct.unpack_from("<H", data, coff + 2)[0]
optsz = struct.unpack_from("<H", data, coff + 16)[0]
opt = coff + 20
magic = struct.unpack_from("<H", data, opt)[0]
ib = struct.unpack_from("<Q", data, opt + 24)[0] if magic == 0x20B else struct.unpack_from("<I", data, opt + 28)[0]
sec = opt + optsz
S = {}
for i in range(nsec):
    o = sec + i * 40
    name = data[o:o + 8].rstrip(b"\0").decode("latin1")
    vs, va, rs, ra = struct.unpack_from("<IIII", data, o + 8)
    S[name] = (va, vs, ra, rs)
print("ImageBase=0x%X  段:" % ib, {k: (hex(v[0]), hex(v[1])) for k, v in S.items()})

pva, pvs, pra, prs = S[".pdata"]
txtva, txtvs, txra, txrs = S[".text"]
n = pvs // 12
ents = []
for i in range(n):
    b, en, uw = struct.unpack_from("<III", data, pra + i * 12)
    if b == 0:
        continue
    ents.append((b, en, uw))
ents.sort()
print(".pdata 条目 %d 个，范围 RVA 0x%X..0x%X" % (len(ents), ents[0][0], ents[-1][1]))


def containing(rva):
    lo, hi = 0, len(ents) - 1
    best = None
    while lo <= hi:
        mid = (lo + hi) // 2
        b, en, uw = ents[mid]
        if rva < b:
            hi = mid - 1
        elif rva >= en:
            lo = mid + 1
        else:
            best = ents[mid]
            break
    return best


def hexat(rva, cnt=32):
    off = txra + (rva - txtva)
    return " ".join("%02X" % x for x in data[off:off + cnt])


for rva in (0xD4860, 0xD486A, 0xD486F, 0x1BDCC8C, 0x40190):
    r = containing(rva)
    print("\nRVA 0x%-8X —— %s" % (rva, "不在 .pdata 里" if r is None else
          "函数 0x%X..0x%X（长 0x%X）" % (r[0], r[1], r[1] - r[0])))
    if r:
        print("   函数开头: %s" % hexat(r[0], 32))
    print("   该 RVA 处: %s" % hexat(rva, 32))
