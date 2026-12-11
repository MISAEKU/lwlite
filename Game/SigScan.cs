using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Text;
using Dalamud.Plugin.Services;

namespace LightwardenLite.Game;

/// <summary>
/// 自己扫特征码，不依赖 Dalamud 的 <see cref="ISigScanner"/>。
///
/// 为什么要有这个：0.8.2 上线后 IK 的钩子突然装不上，报「4 条特征码全部没命中」，
/// 还报第 4 条「命中了 0x…DF0 但第 0 字节不符」。而我们拿游戏主程序**静态扫一遍**，
/// 三条最严的特征码都在文件里，位置还是原来那个 <c>RVA 0xD486A</c>。
///
/// 也就是说：**字节在，扫描器没找到 / 找错了地方。** 那就不猜它为什么了 ——
/// 顺着 PE 头自己把可执行段找出来，自己逐字节比对。这样：
///
///   · 不依赖 Dalamud 的扫描缓存（它按模式字符串缓存结果，命中的可能是别的插件扫过的地址）
///   · 不依赖它对"主模块"的定义
///   · 找到了就是找到了，通配位我们自己核对，不会出现"报告命中但字节不符"这种自相矛盾
///
/// 代价是每次启动多扫几十毫秒 —— 只扫一次，可以忽略。
/// </summary>
internal static class SigScan
{
    /// <summary>把 "48 89 ?? .." 拆成字节数组和通配掩码（true = 这一位必须相等）。</summary>
    public static (byte[] Bytes, bool[] Known) Parse(string pattern)
    {
        var parts = pattern.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var bytes = new byte[parts.Length];
        var known = new bool[parts.Length];
        for (var i = 0; i < parts.Length; i++)
        {
            if (parts[i] is "??" or "?") { known[i] = false; continue; }
            bytes[i] = Convert.ToByte(parts[i], 16);
            known[i] = true;
        }
        return (bytes, known);
    }

    /// <summary>
    /// 在主模块的**可执行段**里找第一处匹配。返回的是模块内 RVA 对应的绝对地址。
    /// 找不到返回 false（不会返回一个没核对过的地址）。
    /// </summary>
    public static unsafe bool TryScan(string pattern, out nint at)
    {
        at = 0;
        var (bytes, known) = Parse(pattern);
        if (bytes.Length < 4 || bytes.Length > 256) return false;

        nint baseAddr;
        try
        {
            using var p = Process.GetCurrentProcess();
            var m = p.MainModule;
            if (m == null) return false;
            baseAddr = m.BaseAddress;
        }
        catch { return false; }
        if (baseAddr == 0) return false;

        var b = (byte*)baseAddr;
        if (b[0] != (byte)'M' || b[1] != (byte)'Z') return false;

        var e_lfanew = *(int*)(b + 0x3C);
        if (e_lfanew <= 0 || e_lfanew > 0x1000) return false;
        if (b[e_lfanew] != (byte)'P' || b[e_lfanew + 1] != (byte)'E') return false;

        var coff = e_lfanew + 4;
        var nsec = *(ushort*)(b + coff + 2);
        var optSize = *(ushort*)(b + coff + 16);
        if (nsec == 0 || nsec > 96) return false;
        var sec = coff + 20 + optSize;

        var n = bytes.Length;
        for (var s = 0; s < nsec; s++)
        {
            var o = sec + s * 40;
            var chars = *(uint*)(b + o + 36);
            if ((chars & 0x20000000u) == 0) continue;              // 不是可执行段，跳过
            var vsize = *(int*)(b + o + 8);
            var vaddr = *(int*)(b + o + 12);
            if (vsize <= n || vaddr <= 0) continue;

            var start = b + vaddr;
            var span = new ReadOnlySpan<byte>(start, vsize - n + 1);
            var first = bytes[0];
            var pos = 0;
            while (pos <= span.Length - 1)
            {
                var i = span[pos..].IndexOf(first);
                if (i < 0) break;
                i += pos;
                var ok = true;
                for (var k = 1; k < n; k++)
                {
                    if (known[k] && span[i + k] != bytes[k]) { ok = false; break; }
                }
                if (ok)
                {
                    at = baseAddr + vaddr + i;
                    return true;
                }
                pos = i + 1;
            }
        }
        return false;
    }

    /// <summary>
    /// 先按给定顺序试所有特征码，自己的扫描器优先；都失败时才退回去问 Dalamud 的扫描器
    /// （它可能命中、但我们仍会自己核对一遍字节）。
    /// </summary>
    public static unsafe bool TryScanAny(string[] patterns, ISigScanner? fallback, out nint at, out int index, out string note)
    {
        at = 0; index = -1; note = "";
        for (var k = 0; k < patterns.Length; k++)
        {
            if (TryScan(patterns[k], out var hit) && hit != 0)
            {
                at = hit;
                index = k;
                note = $"第 {k + 1}/{patterns.Length} 条（自扫）";
                return true;
            }
        }

        if (fallback != null)
        {
            for (var k = 0; k < patterns.Length; k++)
            {
                try
                {
                    if (!fallback.TryScanText(patterns[k], out var cand) || cand == 0) continue;
                    var (bytes, known) = Parse(patterns[k]);
                    var b0 = (byte*)cand;
                    var ok = true;
                    for (var i = 0; i < bytes.Length; i++)
                        if (known[i] && b0[i] != bytes[i]) { ok = false; break; }
                    if (!ok) continue;
                    at = cand;
                    index = k;
                    note = $"第 {k + 1}/{patterns.Length} 条（Dalamud 扫描器）";
                    return true;
                }
                catch { }
            }
        }
        return false;
    }

    /// <summary>给状态栏用：地址换算成 RVA。</summary>
    public static long Rva(nint at)
    {
        if (at == 0) return 0;
        try
        {
            using var p = Process.GetCurrentProcess();
            var m = p.MainModule;
            return m != null ? at - m.BaseAddress : at;
        }
        catch { return at; }
    }

    /// <summary>诊断：把某个地址前后若干字节打成一行。</summary>
    public static unsafe string Hex(nint at, int count)
    {
        if (at == 0) return "（空地址）";
        var sb = new StringBuilder();
        var b = (byte*)at;
        for (var i = 0; i < count; i++) sb.Append(b[i].ToString("X2")).Append(' ');
        return sb.ToString();
    }

    // ── 用 .pdata 反查"某个地址属于哪个函数" ────────────────────────────────
    //
    // 为什么需要它：某个函数开头被别人（别的插件的钩子）改写之后，靠"序言那 10 个字节"
    // 比对就再也不认识了。但 PE 的 .pdata 段里存着**每一个函数**的 [起始 RVA, 结束 RVA)，
    // 这是编译器生成的异常处理表，跟函数体怎么被改无关。只要还能找到函数体里的任何一段
    // 完好字节（锚点），就能顺着它反查出函数的精确起点。

    private static nint modBase;
    private static int pdataVa = -1, pdataSize, textVa, textSize;

    private static unsafe bool LoadPe()
    {
        if (pdataVa >= 0) return pdataVa > 0;
        pdataVa = 0;
        try
        {
            using var p = Process.GetCurrentProcess();
            var m = p.MainModule;
            if (m == null) return false;
            modBase = m.BaseAddress;
            if (modBase == 0) return false;
            var b = (byte*)modBase;
            if (b[0] != (byte)'M' || b[1] != (byte)'Z') return false;
            var e = *(int*)(b + 0x3C);
            if (e <= 0 || e > 0x1000 || b[e] != (byte)'P' || b[e + 1] != (byte)'E') return false;
            var coff = e + 4;
            int nsec = *(ushort*)(b + coff + 2);
            int optSize = *(ushort*)(b + coff + 16);
            if (nsec == 0 || nsec > 96) return false;
            var sec = coff + 20 + optSize;
            for (var s = 0; s < nsec; s++)
            {
                var o = sec + s * 40;
                var name = new string((sbyte*)(b + o), 0, 8).TrimEnd('\0');
                var vsize = *(int*)(b + o + 8);
                var vaddr = *(int*)(b + o + 12);
                if (name == ".pdata" && vaddr > 0 && vsize > 12) { pdataVa = vaddr; pdataSize = vsize; }
                else if (name == ".text" && vaddr > 0 && vsize > 0) { textVa = vaddr; textSize = vsize; }
            }
            if (pdataVa <= 0 || textSize <= 0) { pdataVa = 0; return false; }
            return true;
        }
        catch { pdataVa = 0; return false; }
    }

    /// <summary>某个地址（RVA）所在函数的起点与长度。找不到返回 false。</summary>
    public static unsafe bool FunctionOf(long rva, out nint start, out int size)
    {
        start = 0; size = 0;
        if (!LoadPe() || rva <= 0) return false;
        var p = (byte*)(modBase + pdataVa);
        var n = pdataSize / 12;
        var lo = 0;
        var hi = n - 1;
        var best = -1;
        while (lo <= hi)
        {
            var mid = (lo + hi) >> 1;
            var o = mid * 12;
            var begin = *(uint*)(p + o);
            var end = *(uint*)(p + o + 4);
            if (begin == 0) { break; }
            if (rva < begin) hi = mid - 1;
            else if (rva >= end) lo = mid + 1;
            else { best = o; break; }
        }
        if (best < 0) return false;
        var b2 = *(uint*)(p + best);
        var e2 = *(uint*)(p + best + 4);
        if (e2 <= b2) return false;
        start = modBase + (nint)(uint)b2;
        size = (int)(e2 - b2);
        return true;
    }

    /// <summary>找出一段模式的所有命中地址（最多 max 个）。用于"锚点 → .pdata → 函数起点"。</summary>
    public static unsafe List<nint> FindAll(string pattern, int max)
    {
        var hits = new List<nint>();
        var (bytes, known) = Parse(pattern);
        if (bytes.Length < 4 || !LoadPe()) return hits;
        var b = (byte*)modBase;
        var n = bytes.Length;
        var span = new ReadOnlySpan<byte>(b + textVa, textSize - n + 1);
        var first = bytes[0];
        var pos = 0;
        while (pos <= span.Length - 1 && hits.Count < max)
        {
            var i = span[pos..].IndexOf(first);
            if (i < 0) break;
            i += pos;
            var ok = true;
            for (var k = 1; k < n; k++)
                if (known[k] && span[i + k] != bytes[k]) { ok = false; break; }
            if (ok) hits.Add(modBase + textVa + i);
            pos = i + 1;
        }
        return hits;
    }

    /// <summary>
    /// 兜底定位：拿一段**不在序言里**的完好字节当锚点，逐条反查它所在函数的起点，
    /// 再按 <paramref name="accept"/> 挑选。
    ///
    /// 对动画更新函数来说，锚点是 `movss xmm0,[rcx+?]; mov rdi,rdx` —— 它在函数中间，
    /// 任何只改序言的钩子都碰不到它。
    /// </summary>
    public static unsafe bool TryByAnchor(string anchor, Func<nint, int, bool> accept, out nint start, out string note)
    {
        start = 0; note = "";
        var hits = FindAll(anchor, 16);
        if (hits.Count == 0) { note = $"锚点一处都没命中（{hits.Count}）"; return false; }
        var tried = new StringBuilder();
        foreach (var hit in hits)
        {
            var rva = hit - modBase;
            if (!FunctionOf(rva, out var fs, out var size)) { tried.Append($"0x{rva:X}（无 .pdata） "); continue; }
            if (!accept(fs, size)) { tried.Append($"0x{rva:X}→0x{fs - modBase:X}(长 0x{size:X}) 被否 "); continue; }
            start = fs;
            note = $"锚点 0x{rva:X} → .pdata 反查函数起点 0x{fs - modBase:X}（长 0x{size:X}）";
            return true;
        }
        note = "锚点命中了 " + hits.Count + " 处，但都不接受：" + tried;
        return false;
    }

    /// <summary>
    /// 在 [at, at+size) 这段里找有没有某段模式。用于"这个函数体里到底有没有那个锚点" ——
    /// 读的是活内存，所以函数被别人的钩子改写过的部分会自动对不上（这是我们想要的：只认没被改的那段）。
    /// </summary>
    public static unsafe bool Contains(nint at, int size, string pattern)
    {
        if (at == 0 || size <= 0) return false;
        var (bytes, known) = Parse(pattern);
        var n = bytes.Length;
        if (n < 4 || size < n) return false;

        var span = new ReadOnlySpan<byte>((void*)at, size);
        var first = bytes[0];
        var pos = 0;
        while (pos <= span.Length - n)
        {
            var i = span[pos..(span.Length - n + 1)].IndexOf(first);
            if (i < 0) break;
            i += pos;
            var ok = true;
            for (var k = 1; k < n; k++)
                if (known[k] && span[i + k] != bytes[k]) { ok = false; break; }
            if (ok) return true;
            pos = i + 1;
        }
        return false;
    }

    /// <summary>某个地址开头是不是这段模式（通配位不核对）。</summary>
    public static unsafe bool StartsWith(nint at, string pattern)
    {
        if (at == 0) return false;
        var (bytes, known) = Parse(pattern);
        var b = (byte*)at;
        for (var i = 0; i < bytes.Length; i++)
            if (known[i] && b[i] != bytes[i]) return false;
        return true;
    }

    /// <summary>RVA → 绝对地址（模块基址 + RVA）。</summary>
    public static nint At(long rva)
    {
        if (!LoadPe()) return 0;
        return modBase + (nint)rva;
    }

    /// <summary>看某个地址上是不是一条"跳转"（E9 rel32 或 FF 25 rip 相对）。用来识别**残留钩子**：
    /// 上一版把钩子装在函数体里，插件卸载后如果没拆干净，那里就留下一条指向已释放跳板的 jmp。
    /// </summary>
    public static unsafe bool IsJump(nint at)
    {
        if (at == 0) return false;
        var b = (byte*)at;
        return b[0] == 0xE9 || (b[0] == 0xFF && b[1] == 0x25);
    }

    /// <summary>按固定 RVA 直取：先 .pdata 查它所属函数，再校验。校验不过就返回 false（绝不盲挂）。</summary>
    public static bool Known(long rva, Func<nint, int, bool> accept, out nint start, out int size)
    {
        start = 0; size = 0;
        if (!FunctionOf(rva, out var f, out var sz)) return false;
        if (!accept(f, sz)) return false;
        start = f; size = sz;
        return true;
    }

    /// <summary>
    /// 统一的"找函数"入口：先按中段锚点反查，再按特征码命中地址折回函数起点，最后才问 Dalamud 扫描器。
    /// 每一步的结果都要过 <paramref name="accept"/> —— 找得到但认不出，一律不算数。
    ///
    /// 之所以做成一个共用函数：TrueSun / ShadowMaps / FootIk 三处踩的是同一个坑
    /// （运行时会把函数开头的字节换成间接跳转，见 HANDOFF §3.2f），
    /// 那就该共用同一套"先反查边界、再验身份"的流程，而不是各写一份各有各的漏。
    /// </summary>
    public static bool Resolve(string[] anchors, Func<nint, int, bool> accept, string[] sigs,
                               ISigScanner? scanner, out nint at, out string how)
    {
        at = 0;
        how = "";

        for (var i = 0; i < anchors.Length; i++)
        {
            if (!TryByAnchor(anchors[i], accept, out var s, out var note)) continue;
            at = s;
            how = $"第 {i + 1} 条锚点（{note}）";
            return true;
        }

        for (var i = 0; i < sigs.Length; i++)
        {
            if (!TryScan(sigs[i], out var raw) || raw == 0) continue;
            if (!FunctionOf(Rva(raw), out var f, out var size) || !accept(f, size)) continue;
            at = f;
            how = $"第 {i + 1} 条特征码（RVA 0x{Rva(raw):X}）→ .pdata 函数起点 0x{Rva(f):X}（长 0x{size:X}）";
            return true;
        }

        if (scanner != null && TryScanAny(sigs, scanner, out var raw2, out var idx, out var note2))
        {
            if (FunctionOf(Rva(raw2), out var f2, out var size2) && accept(f2, size2))
            {
                at = f2;
                how = $"Dalamud 扫描器第 {idx + 1} 条（RVA 0x{Rva(raw2):X}）→ 函数 0x{Rva(f2):X}（长 0x{size2:X}）";
                return true;
            }
        }

        how = Describe(anchors, 0);
        return false;
    }

    /// <summary>扫描诊断：一次性把该看的都打出来。</summary>
    public static unsafe string Describe(string[] patterns, params long[] rvas)
    {
        var sb = new StringBuilder();
        if (!LoadPe()) { sb.Append("PE 解析失败（主模块不是 MZ/PE，或没有 .pdata）\n"); }
        else
        {
            sb.Append($"模块基址 0x{modBase:X}｜.text RVA 0x{textVa:X} 长 0x{textSize:X}｜.pdata RVA 0x{pdataVa:X} 长 0x{pdataSize:X}\n");
        }
        for (var i = 0; i < patterns.Length; i++)
        {
            var hits = FindAll(patterns[i], 8);
            if (hits.Count == 0) sb.Append($"  [{i + 1}] 未命中  {patterns[i]}\n");
            else
            {
                sb.Append($"  [{i + 1}] 命中 {hits.Count} 处：");
                for (var k = 0; k < hits.Count; k++) sb.Append($"0x{hits[k] - modBase:X} ");
                sb.Append(" ").Append(patterns[i]).Append('\n');
            }
        }
        foreach (var r in rvas)
        {
            var at = modBase + (nint)r;
            var isFunc = FunctionOf(r, out var fs, out var size);
            sb.Append($"  RVA 0x{r:X} = {Hex(at, 24)}");
            if (isFunc)
            {
                var from = (long)(fs - modBase);
                sb.Append($"｜所属函数 0x{from:X}..0x{from + size:X}（长 0x{size:X}）");
            }
            else sb.Append("｜不在 .pdata");
            var stub = StubInfo(at);
            if (stub.Length > 0) sb.Append("｜").Append(stub);
            sb.Append('\n');
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>某个模式在整个 .text 里出现几次。</summary>
    public static int Count(string pattern) => FindAll(pattern, int.MaxValue).Count;

    /// <summary>
    /// 如果这个地址开头是一条"间接跳转桩"（<c>FF 24 25 disp32</c> / <c>FF 25 rel32</c>），
    /// 把它的槽位地址和槽位里的目标一起报出来。
    ///
    /// 为什么需要：这台机器上 <c>0xD4860</c> 在**运行中的进程**里是
    /// <c>FF 24 25 20 28 00 40 90 90 90</c>（jmp qword ptr [0x40002820]），
    /// 而磁盘上的 exe 那里是 <c>48 89 5C 24 08 …</c>。也就是说运行时有东西把函数开头
    /// 整段换成了经指针槽的间接跳转 —— 靠"序言字节"认函数在这里必然失败。
    /// </summary>
    public static unsafe string StubInfo(nint at)
    {
        if (at == 0) return "";
        var b = (byte*)at;
        if (b[0] == 0xFF && b[1] == 0x24 && b[2] == 0x25)
        {
            var slot = *(uint*)(at + 3);
            nint target = 0;
            try { target = *(nint*)(uint)slot; } catch { }
            return $"入口是 jmp [0x{slot:X}]" + (target != 0 ? $" → 0x{target:X}（RVA 0x{target - modBase:X}）" : "");
        }
        if (b[0] == 0xFF && b[1] == 0x25)
        {
            var disp = *(int*)(at + 2);
            var slot = at + 6 + disp;
            nint target = 0;
            try { target = *(nint*)slot; } catch { }
            return $"入口是 jmp [0x{slot:X}]" + (target != 0 ? $" → 0x{target:X}（RVA 0x{target - modBase:X}）" : "");
        }
        return "";
    }
}
