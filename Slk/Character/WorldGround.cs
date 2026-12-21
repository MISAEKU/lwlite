// SPDX-License-Identifier: AGPL-3.0-or-later
// Ported from Kinesis (Adapter/WorldGround.cs, Runtime/WorldGroundMath.cs, Adapter/GroundMaterials.cs),
// which in turn adapted Lightwarden's WorldGround (C) 2026 hbyunjoe.
//
// 为什么需要它：FFXIV 楼梯的**碰撞面**是一条平滑斜坡（BGCollisionModule 射线只能打到这个假斜坡），
// 而**视觉上的楼梯**（一级一级的踏面 + 立面）在场景的 BgPart / 地形 plate 模型网格里。
// Kinesis 的 ITerrainProbe.Sample 除了打碰撞射线，还会用这里烘焙的模型地面去替换读数：
// 只要模型高度与碰撞高度差超过 agreement，就以模型（真实踏面）为准。
// 没有这一层，8 点剖面看到的永远是斜坡 → StepState 的 "连续斜坡不算楼梯段" 判定直接放弃，
// 脚也只能落在拟合出来的斜面上。
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine;
using FFXIVClientStructs.FFXIV.Client.LayoutEngine.Layer;
using Lumina.Data.Files;
using Lumina.Models.Materials;
using Lumina.Models.Models;
using SceneObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.Object;
using SceneDrawObject = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.DrawObject;

namespace Slk.Character;

/// <summary>Kinesis GroundMaterials 的移植：按材质 shader 判定这块网格是不是可站立的实体地面。</summary>
internal static class GroundMaterials
{
    private const uint GAlphaThreshold = 0x29AC0223u;
    internal const uint AlphaTestKey = 0xA9A3EE25u, AlphaTestOn = 0x72AAA9AEu;
    private const uint GNormalUVScale = 0xBB99CF76u, GColorUVScale = 0xA5D02C52u;
    internal const uint CrystalKey = 0x59C8D2C1u, CrystalTextured = 0x9A77AA04u;
    private static readonly string[] NoCastShaders =
        { "water.shpk", "river.shpk", "lightshaft.shpk", "verticalfog.shpk", "bguvscroll.shpk", "bgdecal.shpk" };
    private static readonly string[] NeverCutShaders = { "bgcolorchange.shpk", "bgcrestchange.shpk" };
    internal enum CastKind : byte { None = 0, Solid = 1, CutOut = 2 }
    internal readonly record struct CutRule(CastKind Kind, float Threshold, Vector2 UvScale);

    internal static string TerrainFolder(string? gamePath, string? sheetBg)
    {
        static string Clean(string? t) => (t ?? "").Trim().Replace('\\', '/').TrimEnd('/');
        var g = Clean(gamePath);
        if (g.EndsWith(".tera", StringComparison.OrdinalIgnoreCase)) { var i = g.LastIndexOf('/'); g = i > 0 ? g[..i] : ""; }
        if (g.StartsWith("bg/", StringComparison.OrdinalIgnoreCase) && g.EndsWith("/bgplate", StringComparison.OrdinalIgnoreCase)) return g;
        var b = Clean(sheetBg);
        if (b.StartsWith("bg/", StringComparison.OrdinalIgnoreCase)) b = b[3..];
        var k = b.IndexOf("/level/", StringComparison.OrdinalIgnoreCase);
        return k > 0 ? "bg/" + b[..k] + "/bgplate" : "";
    }

    /// <summary>A terrain plate's model, by its path (.../bgplate/0012.mdl).</summary>
    internal static bool IsPlate(string? path) => path != null && path.Replace('\\', '/').Contains("/bgplate/", StringComparison.OrdinalIgnoreCase);

    internal static string PlatePath(string folder, int index) => folder + "/" + index.ToString("D4", CultureInfo.InvariantCulture) + ".mdl";

    /// <summary>The level distance from a point to a plate's square (0 inside it).</summary>
    internal static float PlateDistXZ(float px, float pz, float cx, float cz, float half)
    {
        var dx = MathF.Max(MathF.Abs(px - cx) - half, 0f);
        var dz = MathF.Max(MathF.Abs(pz - cz) - half, 0f);
        return MathF.Sqrt(dx * dx + dz * dz);
    }

    internal static CutRule ShadowRule(string shpk, IReadOnlyList<(uint Category, uint Value)> keys, Func<uint, float[]?> constant)
    {
        var name = shpk.ToLowerInvariant();
        var slash = name.LastIndexOf('/');
        if (slash >= 0) name = name[(slash + 1)..];
        foreach (var s in NoCastShaders) if (name == s) return new CutRule(CastKind.None, 0f, Vector2.One);
        uint? KeyOf(uint id) { foreach (var (k, v) in keys) if (k == id) return v; return null; }
        if (KeyOf(AlphaTestKey) != AlphaTestOn) return new CutRule(CastKind.Solid, 0f, Vector2.One);
        foreach (var s in NeverCutShaders) if (name == s) return new CutRule(CastKind.Solid, 0f, Vector2.One);
        var t = constant(GAlphaThreshold) is { Length: > 0 } a ? a[0] : 0f;
        if (!(t > 0f)) return new CutRule(CastKind.Solid, 0f, Vector2.One);
        if (t > 1f) return new CutRule(CastKind.None, t, Vector2.One);
        if (name == "crystal.shpk" && (KeyOf(CrystalKey) ?? CrystalTextured) != CrystalTextured) return new CutRule(CastKind.Solid, t, Vector2.One);
        Vector2 Scale(uint id) => constant(id) is { } v ? new Vector2(v.Length > 0 ? v[0] : 1f, v.Length > 1 ? v[1] : 1f) : Vector2.One;
        var uv = Scale(GNormalUVScale) * Scale(GColorUVScale);
        if (!float.IsFinite(uv.X) || !float.IsFinite(uv.Y)) uv = Vector2.One;
        return new CutRule(CastKind.CutOut, t, uv);
    }

    internal static float[]? ConstantOf(MtrlFile mf, uint id)
    {
        if (mf.Constants == null || mf.ShaderValues == null) return null;
        foreach (var k in mf.Constants)
        {
            if (k.ConstantId != id) continue;
            var at = k.ValueOffset / 4; var n = k.ValueSize / 4;
            if (at < 0 || n <= 0 || at + n > mf.ShaderValues.Length) return null;
            return mf.ShaderValues.AsSpan(at, n).ToArray();
        }
        return null;
    }
}

/// <summary>Kinesis GroundPiece 的移植：一个已摆放的场景部件里所有「朝上、可站立」的三角形 + 0.5 m 网格索引。</summary>
internal sealed class GroundPiece
{
    public const float Cell = 0.5f;
    public const int MaxCells = 1_000_000;
    public const int MaxListed = 8_000_000;
    public const float SoftOver = 0.02f;
    public const float MinUp = 0.64f;
    public const float Down = 0.40f;
    public const float Up = 0.15f;
    public const int BigCells = 256;
    public const int Coarse = 16;
    public const int MaxTriangles = 400_000;
    private const float Edge = 0.002f;

    public readonly float[] V;
    public readonly float[] N;
    public readonly bool[] Soft;
    private readonly float cell;
    public readonly float MinX, MinZ, MaxX, MaxZ, MinY, MaxY;
    private readonly int gx, gz;
    private readonly int[] start;
    private readonly int[] tris;
    private readonly int cgx, cgz;
    private readonly int[] cstart;
    private readonly int[] ctris;
    private readonly int[] big;
    public int Triangles => V.Length / 9;
    public int Wide => big.Length;
    public long Bytes => V.Length * 4L + N.Length * 4L + Soft.Length + (start.Length + tris.Length + cstart.Length + ctris.Length + big.Length) * 4L;

    private GroundPiece(float[] v, float[] n, bool[] soft, float cell, float minX, float minZ, float maxX, float maxZ, float minY, float maxY,
                        int gx, int gz, int[] start, int[] tris, int cgx, int cgz, int[] cstart, int[] ctris, int[] big)
    {
        this.cgx = cgx; this.cgz = cgz; this.cstart = cstart; this.ctris = ctris;
        V = v; N = n; Soft = soft; this.cell = cell; MinX = minX; MinZ = minZ; MaxX = maxX; MaxZ = maxZ; MinY = minY; MaxY = maxY;
        this.gx = gx; this.gz = gz; this.start = start; this.tris = tris; this.big = big;
    }

    /// <summary>One placed part.</summary>
    public static GroundPiece? Build(IReadOnlyList<(float[] Pos, uint[] Idx, bool Soft)> meshes, Matrix4x4 world)
    {
        var v = new List<float>();
        var n = new List<float>();
        var sf = new List<bool>();
        float minX = float.MaxValue, minZ = float.MaxValue, minY = float.MaxValue, maxX = float.MinValue, maxZ = float.MinValue, maxY = float.MinValue;
        foreach (var (pos, idx, soft) in meshes)
        {
            var nv = pos.Length / 3;
            for (var k = 0; k + 2 < idx.Length; k += 3)
            {
                uint i0 = idx[k], i1 = idx[k + 1], i2 = idx[k + 2];
                if (i0 >= nv || i1 >= nv || i2 >= nv) continue;
                var a = Vector3.Transform(new Vector3(pos[i0 * 3], pos[i0 * 3 + 1], pos[i0 * 3 + 2]), world);
                var b = Vector3.Transform(new Vector3(pos[i1 * 3], pos[i1 * 3 + 1], pos[i1 * 3 + 2]), world);
                var c = Vector3.Transform(new Vector3(pos[i2 * 3], pos[i2 * 3 + 1], pos[i2 * 3 + 2]), world);
                var nn = Vector3.Cross(b - a, c - a);
                var len = nn.Length();
                if (!(len > 1e-10f) || !float.IsFinite(len)) continue;
                if (!(MathF.Abs(nn.Y) > MinUp * len)) continue;
                nn /= nn.Y < 0f ? -len : len;
                v.Add(a.X); v.Add(a.Y); v.Add(a.Z); v.Add(b.X); v.Add(b.Y); v.Add(b.Z); v.Add(c.X); v.Add(c.Y); v.Add(c.Z);
                n.Add(nn.X); n.Add(nn.Y); n.Add(nn.Z);
                sf.Add(soft);
                minX = MathF.Min(minX, MathF.Min(a.X, MathF.Min(b.X, c.X))); maxX = MathF.Max(maxX, MathF.Max(a.X, MathF.Max(b.X, c.X)));
                minZ = MathF.Min(minZ, MathF.Min(a.Z, MathF.Min(b.Z, c.Z))); maxZ = MathF.Max(maxZ, MathF.Max(a.Z, MathF.Max(b.Z, c.Z)));
                minY = MathF.Min(minY, MathF.Min(a.Y, MathF.Min(b.Y, c.Y))); maxY = MathF.Max(maxY, MathF.Max(a.Y, MathF.Max(b.Y, c.Y)));
                if (v.Count / 9 > MaxTriangles) return null;
            }
        }
        var count = v.Count / 9;
        if (count == 0) return null;
        if (!float.IsFinite(maxX - minX) || !float.IsFinite(maxZ - minZ)) return null;
        var Cell = MathF.Max(GroundPiece.Cell, MathF.Sqrt(MathF.Max(maxX - minX, 0.01f) * MathF.Max(maxZ - minZ, 0.01f) / MaxCells) * 1.01f);
        var gx = Math.Max(1, (int)MathF.Ceiling((maxX - minX) / Cell));
        var gz = Math.Max(1, (int)MathF.Ceiling((maxZ - minZ) / Cell));
        if ((long)gx * gz > MaxCells * 2L) return null;
        var va = v.ToArray();
        var counts = new int[gx * gz + 1];
        var wides = new List<int>();
        var spans = new (int X0, int Z0, int X1, int Z1)[count];
        for (var t = 0; t < count; t++)
        {
            var o = t * 9;
            float x0 = MathF.Min(va[o], MathF.Min(va[o + 3], va[o + 6])), x1 = MathF.Max(va[o], MathF.Max(va[o + 3], va[o + 6]));
            float z0 = MathF.Min(va[o + 2], MathF.Min(va[o + 5], va[o + 8])), z1 = MathF.Max(va[o + 2], MathF.Max(va[o + 5], va[o + 8]));
            var s = (X0: Math.Clamp((int)((x0 - Edge - minX) / Cell), 0, gx - 1), Z0: Math.Clamp((int)((z0 - Edge - minZ) / Cell), 0, gz - 1),
                     X1: Math.Clamp((int)((x1 + Edge - minX) / Cell), 0, gx - 1), Z1: Math.Clamp((int)((z1 + Edge - minZ) / Cell), 0, gz - 1));
            spans[t] = s;
            if ((long)(s.X1 - s.X0 + 1) * (s.Z1 - s.Z0 + 1) > BigCells) { wides.Add(t); continue; }
            for (var z = s.Z0; z <= s.Z1; z++) for (var x = s.X0; x <= s.X1; x++) counts[z * gx + x + 1]++;
        }
        long listed = 0;
        for (var i = 1; i < counts.Length; i++) { listed += counts[i]; if (listed > MaxListed) return null; counts[i] += counts[i - 1]; }
        var fill = new int[gx * gz];
        var list = new int[counts[^1]];
        var isWide = new bool[count];
        foreach (var t in wides) isWide[t] = true;
        for (var t = 0; t < count; t++)
        {
            if (isWide[t]) continue;
            var s = spans[t];
            for (var z = s.Z0; z <= s.Z1; z++)
                for (var x = s.X0; x <= s.X1; x++) { var cell = z * gx + x; list[counts[cell] + fill[cell]++] = t; }
        }
        int cgx = (gx + Coarse - 1) / Coarse, cgz = (gz + Coarse - 1) / Coarse;
        var ccounts = new int[cgx * cgz + 1];
        var bigs = new List<int>();
        foreach (var t in wides)
        {
            var s = spans[t];
            int x0 = s.X0 / Coarse, x1 = s.X1 / Coarse, z0 = s.Z0 / Coarse, z1 = s.Z1 / Coarse;
            if ((long)(x1 - x0 + 1) * (z1 - z0 + 1) > BigCells) { bigs.Add(t); isWide[t] = false; continue; }
            for (var z = z0; z <= z1; z++) for (var x = x0; x <= x1; x++) ccounts[z * cgx + x + 1]++;
        }
        long clisted = 0;
        for (var i = 1; i < ccounts.Length; i++) { clisted += ccounts[i]; if (clisted > MaxListed) return null; ccounts[i] += ccounts[i - 1]; }
        var cfill = new int[cgx * cgz];
        var clist = new int[ccounts[^1]];
        foreach (var t in wides)
        {
            if (!isWide[t]) continue;
            var s = spans[t];
            for (var z = s.Z0 / Coarse; z <= s.Z1 / Coarse; z++)
                for (var x = s.X0 / Coarse; x <= s.X1 / Coarse; x++) { var cell = z * cgx + x; clist[ccounts[cell] + cfill[cell]++] = t; }
        }
        return new GroundPiece(va, n.ToArray(), sf.ToArray(), Cell, minX, minZ, maxX, maxZ, minY, maxY, gx, gz, counts, list, cgx, cgz, ccounts, clist,
                               bigs.ToArray());
    }

    /// <summary>The highest walkable surface of this piece straight under or over (x, z) with its height in [low, high].</summary>
    public bool Ground(float x, float z, float low, float high, float softHigh, ref float best, ref Vector3 normal)
    {
        if (x < MinX - Edge || x > MaxX + Edge || z < MinZ - Edge || z > MaxZ + Edge || high < MinY || low > MaxY) return false;
        var found = false;
        var cx = Math.Clamp((int)((x - MinX) / cell), 0, gx - 1);
        var cz = Math.Clamp((int)((z - MinZ) / cell), 0, gz - 1);
        var at = cz * gx + cx;
        for (var i = start[at]; i < start[at + 1]; i++) found |= Hit(tris[i], x, z, low, high, softHigh, ref best, ref normal);
        var cat = Math.Min(cz / Coarse, cgz - 1) * cgx + Math.Min(cx / Coarse, cgx - 1);
        for (var i = cstart[cat]; i < cstart[cat + 1]; i++) found |= Hit(ctris[i], x, z, low, high, softHigh, ref best, ref normal);
        foreach (var t in big) found |= Hit(t, x, z, low, high, softHigh, ref best, ref normal);
        return found;
    }

    private bool Hit(int t, float x, float z, float low, float high, float softHigh, ref float best, ref Vector3 normal)
    {
        var o = t * 9;
        float ax = V[o], ay = V[o + 1], az = V[o + 2], bx = V[o + 3], by = V[o + 4], bz = V[o + 5], cx = V[o + 6], cy = V[o + 7], cz = V[o + 8];
        var d = (bz - cz) * (ax - cx) + (cx - bx) * (az - cz);
        if (MathF.Abs(d) < 1e-12f) return false;
        var u = ((bz - cz) * (x - cx) + (cx - bx) * (z - cz)) / d;
        var w = ((cz - az) * (x - cx) + (ax - cx) * (z - cz)) / d;
        var q = 1f - u - w;
        var slack = Edge / MathF.Sqrt(MathF.Abs(d));
        if (u < -slack || w < -slack || q < -slack) return false;
        var y = u * ay + w * by + q * cy;
        if (!(y >= low && y <= high) || (best > float.NegativeInfinity && y <= best) || (Soft[t] && y > softHigh)) return false;
        best = y;
        normal = new Vector3(N[t * 3], N[t * 3 + 1], N[t * 3 + 2]);
        return true;
    }
}

/// <summary>What is known round the followed characters at one moment.</summary>
internal sealed class GroundSet
{
    public static readonly GroundSet Empty = new(Array.Empty<GroundPiece>(), Array.Empty<float>());
    public readonly GroundPiece[] Pieces;
    private readonly float[] boxes;
    private readonly float[] unread;

    public GroundSet(GroundPiece[] pieces, float[] unreadCircles)
    {
        Pieces = pieces; unread = unreadCircles;
        boxes = new float[pieces.Length * 6];
        for (var i = 0; i < pieces.Length; i++)
        {
            var p = pieces[i];
            boxes[i * 6] = p.MinX - 0.01f; boxes[i * 6 + 1] = p.MaxX + 0.01f; boxes[i * 6 + 2] = p.MinZ - 0.01f; boxes[i * 6 + 3] = p.MaxZ + 0.01f;
            boxes[i * 6 + 4] = p.MinY; boxes[i * 6 + 5] = p.MaxY;
        }
    }

    /// <summary>The ground under a point: 碰撞高度 collision 附近 [collision-0.40, collision+0.15] 内最高的可站立模型表面。</summary>
    public bool Ground(float x, float z, float collision, out float height, out Vector3 normal)
    {
        height = collision; normal = Vector3.UnitY;
        if (Pieces.Length == 0 || !float.IsFinite(x + z + collision)) return false;
        float low = collision - GroundPiece.Down, high = collision + GroundPiece.Up, softHigh = collision + GroundPiece.SoftOver;
        // 未读完的部件只在自己的世界包围盒（略放宽）与本次搜索高度区间相交时才挡答案：
        // 以前按包围球半径挡，一个大部件（或挂在头顶的装饰件）没读完就能把脚下一整片模型地面挡掉，
        // 脚就短暂掉回碰撞平面（站在绳索圈里就是左腿每隔几秒「完全升起」再沉下去）。
        for (var i = 0; i + 5 < unread.Length; i += 6)
        {
            if (x < unread[i] || x > unread[i + 1] || z < unread[i + 2] || z > unread[i + 3]) continue;
            if (high < unread[i + 4] || low > unread[i + 5]) continue;
            return false;
        }
        var best = float.NegativeInfinity;
        var found = false;
        var n = Vector3.UnitY;
        for (int i = 0, b = 0; i < Pieces.Length; i++, b += 6)
        {
            if (x < boxes[b] || x > boxes[b + 1] || z < boxes[b + 2] || z > boxes[b + 3] || high < boxes[b + 4] || low > boxes[b + 5]) continue;
            found |= Pieces[i].Ground(x, z, low, high, softHigh, ref best, ref n);
        }
        if (!found) return false;
        height = best; normal = n;
        return true;
    }
}

/// <summary>
/// Kinesis WorldGround 的移植：扫描角色附近的 BgPart 实例与地形 plate 模型，把可视网格里朝上的三角形
/// 烘成 <see cref="GroundPiece"/> 并发布成 <see cref="GroundSet"/>。模型读取与建索引在后台线程完成。
/// </summary>
internal sealed class WorldGround
{
    public const float Reach = 4f;
    public const float Wide = 25f;
    public const float ScanEvery = 1.0f;
    public const float ScanMoved = 2.0f;
    public const float ScanSoonest = 0.25f;
    public const int MaxParts = 240;
    public const long MaxModelBytes = 48L << 20;
    public const long MaxPieceBytes = 64L << 20;
    public const long MovingFor = 10_000;

    private sealed class ModelTris
    {
        public readonly List<(float[] Pos, uint[] Idx, bool Soft)> Meshes = new();
        public long Bytes; public long Used;
    }
    private readonly record struct Pose(Vector3 Pos, Quaternion Rot, Vector3 Scale);
    private sealed class Placed
    {
        public string Path = ""; public Pose At; public GroundPiece? Piece;
        public bool Built, Asked, Hold, Over;
        public long Seen; public float Near; public Vector3 C; public float R;
        public Vector3 BMin, BMax; // 世界包围盒（未读完时用来判断这块部件会不会影响某个查询点）
    }
    private readonly record struct Sphere(Pose At, string Path, Vector3 C, float R, Vector3 BMin, Vector3 BMax, long Seen);

    private readonly IPluginLog log;
    private readonly Dictionary<nint, Placed> placed = new();
    private readonly Dictionary<nint, long> movingUntil = new();
    private readonly Dictionary<nint, Sphere> spheres = new();
    private readonly HashSet<string> boundsAsked = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<(string Path, float X, float Z)> plates = new();
    private float plateHalf;
    private nint plateLayout; private uint plateZone = uint.MaxValue; private bool plateTried;
    private Vector3[] lastPoints = Array.Empty<Vector3>();
    private uint zone = uint.MaxValue;
    private long lastScan;
    private bool dirty;
    private readonly ConcurrentQueue<(int Gen, nint Key, string Path, Pose At, bool BoundsOnly)> jobs = new();
    private readonly ConcurrentQueue<(int Gen, nint Key, string Path, Pose At, GroundPiece? Piece)> done = new();
    private readonly ConcurrentDictionary<string, (Vector3 Min, Vector3 Max)> modelBounds = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ModelTris?> models = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, byte> materialKind = new(StringComparer.OrdinalIgnoreCase);
    // 已烘好的部件按（模型路径 + 摆放位姿）缓存：部件因为别的角色走近/走远在 Reach 边界上进进出出时直接复用，
    // 不再重新排队、重新建索引、重新进 unread 列表挡答案。
    private readonly Dictionary<(string Path, Pose At), (GroundPiece? Piece, long Used)> pieceCache = new();
    private const long MaxPieceCacheBytes = 48L << 20;
    private long pieceCacheBytes;
    private long modelBytes;
    private Task? worker;
    private volatile int gen;
    private volatile bool stopping;
    private bool purge;
    private volatile GroundSet set = GroundSet.Empty;
    private int asked, answered;

    public WorldGround(IPluginLog log) { this.log = log; }

    public string Status { get; private set; } = "Off.";
    public int Parts { get; private set; }
    public int Pieces { get; private set; }
    public int Waiting { get; private set; }
    public int LeftOut { get; private set; }
    public int Walked { get; private set; }
    public float WalkMs { get; private set; }
    public float PieceMb { get; private set; }
    public int WideMost { get; private set; }
    public int AskedLast { get; private set; }
    public int AnsweredLast { get; private set; }
    public bool Ready => set.Pieces.Length > 0;

    /// <summary>The ground under a point near the collision's ground there.</summary>
    public bool Ground(float x, float z, float collision, out float height, out Vector3 normal)
    {
        var s = set;
        if (s.Pieces.Length == 0) { height = collision; normal = Vector3.UnitY; return false; }
        Interlocked.Increment(ref asked);
        if (!s.Ground(x, z, collision, out height, out normal)) return false;
        Interlocked.Increment(ref answered);
        return true;
    }

    private void Forget()
    {
        gen++;
        placed.Clear(); movingUntil.Clear(); spheres.Clear(); boundsAsked.Clear();
        plates.Clear(); plateTried = false; plateHalf = 0f;
        while (jobs.TryDequeue(out _)) { }
        while (done.TryDequeue(out _)) { }
        pieceCache.Clear(); pieceCacheBytes = 0;
        set = GroundSet.Empty;
        lastPoints = Array.Empty<Vector3>();
        Parts = 0; Pieces = 0; Waiting = 0; LeftOut = 0; PieceMb = 0f; WideMost = 0;
        lastScan = 0;
        purge = true;
    }

    /// <summary>Once a frame, the frame update's thread.</summary>
    public void Frame(bool on, bool inWorld, uint territory, IReadOnlyList<Vector3> points, IDataManager data)
    {
        AskedLast = Interlocked.Exchange(ref asked, 0);
        AnsweredLast = Interlocked.Exchange(ref answered, 0);
        if (purge && (worker == null || worker.IsCompleted))
        {
            purge = false;
            models.Clear(); materialKind.Clear(); modelBounds.Clear(); modelBytes = 0;
            boundsAsked.Clear();
        }
        if (!on || !inWorld)
        {
            if (zone != uint.MaxValue || placed.Count > 0 || set.Pieces.Length > 0) { Forget(); zone = uint.MaxValue; }
            Status = on ? "Waiting for the world." : "Off.";
            return;
        }
        if (territory != zone) { Forget(); zone = territory; }
        var now = Environment.TickCount64;
        try
        {
            while (done.TryDequeue(out var r))
            {
                if (r.Gen != gen || !placed.TryGetValue(r.Key, out var pl) || pl.At != r.At
                    || !string.Equals(pl.Path, r.Path, StringComparison.OrdinalIgnoreCase)) continue;
                pl.Piece = r.Piece; pl.Built = true; dirty = true;
                CachePiece(r.Path, r.At, r.Piece, now);
            }
            var scanned = true;
            if (points.Count > 0)
            {
                var since = (now - lastScan) / 1000f;
                if (lastScan == 0 || since >= ScanEvery || (since >= ScanSoonest && MovedAway(points, lastPoints)))
                {
                    var pts = lastPoints.Length == points.Count ? lastPoints : new Vector3[points.Count];
                    for (var i = 0; i < pts.Length; i++) pts[i] = points[i];
                    lastScan = now; lastPoints = pts;
                    scanned = Scan(pts, now, data);
                }
            }
            if (dirty) Publish();
            if (!jobs.IsEmpty && !stopping && !purge && (worker == null || worker.IsCompleted))
                worker = Task.Run(() => Work(data));
            Status = !scanned ? "No layout." : points.Count == 0 ? "Nobody followed." : Waiting > 0 ? "Reading the models near." : "Ready.";
        }
        catch (Exception ex)
        {
            log.Warning($"Slk: the ground from the world's models: {ex.Message}");
            Forget();
            lastScan = now;
            Status = "Stopped for a moment: " + ex.Message;
        }
    }

    private static bool MovedAway(IReadOnlyList<Vector3> pts, Vector3[] last)
    {
        for (var i = 0; i < pts.Count; i++)
        {
            var p = pts[i];
            var near = float.MaxValue;
            foreach (var q in last) near = MathF.Min(near, Vector3.DistanceSquared(p, q));
            if (near > ScanMoved * ScanMoved) return true;
        }
        return false;
    }

    private static float NearTo(Vector3[] pts, Vector3 c, float r)
    {
        var near = float.MaxValue;
        foreach (var q in pts) near = MathF.Min(near, Vector3.Distance(q, c));
        return near - r;
    }

    private unsafe void FindPlates(LayoutManager* layout, IDataManager data)
    {
        if (plateTried && plateLayout == (nint)layout && plateZone == layout->TerritoryTypeId) return;
        plateTried = true; plateLayout = (nint)layout; plateZone = layout->TerritoryTypeId;
        plates.Clear(); plateHalf = 0f;
        var gamePath = "";
        foreach (var t in layout->Terrains)
        {
            var tm = t.Item2.Value;
            if (tm == null) continue;
            gamePath = tm->PathString ?? "";
            if (gamePath.Length > 0) break;
        }
        var bg = "";
        var sheet = data.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
        if (sheet != null && sheet.TryGetRow(layout->TerritoryTypeId, out var row)) bg = row.Bg.ToString();
        var folder = GroundMaterials.TerrainFolder(gamePath, bg);
        if (folder.Length == 0) return;
        var tera = data.GetFile<TeraFile>(folder + "/terrain.tera");
        if (tera == null || tera.PlateCount == 0 || tera.PlateSize == 0 || tera.PlateCount > 4096) return;
        plateHalf = tera.PlateSize * 0.5f;
        for (var i = 0; i < (int)tera.PlateCount; i++)
        {
            var c = tera.GetPlatePosition(i);
            if (!float.IsFinite(c.X + c.Y)) continue;
            plates.Add((GroundMaterials.PlatePath(folder, i), c.X, c.Y));
        }
    }

    private unsafe bool Scan(Vector3[] pts, long now, IDataManager data)
    {
        var world = LayoutWorld.Instance();
        var layout = world == null ? null : world->ActiveLayout;
        if (layout == null)
        {
            if (placed.Count > 0 || set.Pieces.Length > 0) { placed.Clear(); spheres.Clear(); set = GroundSet.Empty; Parts = 0; Pieces = 0; Waiting = 0; }
            return false;
        }
        var t0 = Stopwatch.GetTimestamp();
        try { FindPlates(layout, data); } catch { plates.Clear(); }
        var mid = Vector3.Zero;
        foreach (var q in pts) mid += q;
        mid /= pts.Length;
        var midR = 0f;
        foreach (var q in pts) midR = MathF.Max(midR, Vector3.Distance(q, mid));
        var walked = 0;
        var want = new List<(float D, nint Key, string Path, Pose At, Vector3 C, float R, Vector3 BMin, Vector3 BMax)>();
        var key = InstanceType.BgPart;
        if (layout->InstancesByType.TryGetValuePointer(in key, out var bb) && bb != null && bb->Value != null)
            foreach (var entry in *bb->Value)
            {
                walked++;
                var inst = (BgPartsLayoutInstance*)entry.Item2.Value;
                if (inst == null || inst->GraphicsObject == null) continue;
                var g = (SceneObject*)inst->GraphicsObject;
                if (!((SceneDrawObject*)inst->GraphicsObject)->IsVisible) continue;
                Vector3 pos = g->Position;
                var sphere = MathF.Max(inst->BoundingSphereSize, 0.5f);
                if (!float.IsFinite(pos.X + pos.Y + pos.Z + sphere)) continue;
                var k = (nint)inst;
                var known = spheres.TryGetValue(k, out var sp);
                var far = known ? Vector3.Distance(sp.C, mid) - sp.R - midR - Reach : Vector3.Distance(pos, mid) - sphere - midR - Wide;
                if (far > 0f && !(known && sp.At.Pos != pos)) continue;
                Quaternion rot = g->Rotation;
                Vector3 scale = g->Scale;
                if (!float.IsFinite(rot.X + rot.Y + rot.Z + rot.W + scale.X + scale.Y + scale.Z)) continue;
                var at = new Pose(pos, rot, scale);
                string path;
                Vector3 c, bmin, bmax; float r;
                if (known && sp.At == at) { path = sp.Path; c = sp.C; r = sp.R; bmin = sp.BMin; bmax = sp.BMax; spheres[k] = sp with { Seen = now }; }
                else
                {
                    if (NearTo(pts, pos, sphere) > Wide) { if (known) spheres.Remove(k); continue; }
                    try { var s = inst->GetPrimaryPath(); path = s.HasValue ? s.ToString() : ""; } catch { path = ""; }
                    if (!path.EndsWith(".mdl", StringComparison.OrdinalIgnoreCase)) continue;
                    if (modelBounds.TryGetValue(path, out var mb))
                    {
                        WorldBox(mb.Min, mb.Max, at, out c, out r, out bmin, out bmax);
                        if (!float.IsFinite(c.X + c.Y + c.Z + r + bmin.X + bmax.X)) continue;
                        spheres[k] = new Sphere(at, path, c, r, bmin, bmax, now);
                    }
                    else
                    {
                        if (boundsAsked.Add(path)) jobs.Enqueue((gen, 0, path, default, true));
                        c = pos; r = sphere;
                        bmin = pos - new Vector3(sphere); bmax = pos + new Vector3(sphere);
                    }
                }
                var near = NearTo(pts, c, r);
                if (near > Reach) continue;
                want.Add((near, k, path, at, c, r, bmin, bmax));
            }
        Walked = walked;
        for (var i = 0; i < plates.Count; i++)
        {
            var (platePath, x, z) = plates[i];
            var near = float.MaxValue;
            foreach (var q in pts) near = MathF.Min(near, GroundMaterials.PlateDistXZ(q.X, q.Z, x, z, plateHalf));
            if (near > Reach) continue;
            want.Add((near, -(nint)(i + 1), platePath, new Pose(new Vector3(x, 0f, z), Quaternion.Identity, Vector3.One), new Vector3(x, 0f, z), plateHalf * 1.4143f,
                      new Vector3(x - plateHalf, -1000f, z - plateHalf), new Vector3(x + plateHalf, 1000f, z + plateHalf)));
        }
        if (want.Count > MaxParts) { want.Sort((a, b) => a.D.CompareTo(b.D)); want.RemoveRange(MaxParts, want.Count - MaxParts); }
        var waiting = 0;
        foreach (var (near, k, path, at, c, r, bmin, bmax) in want)
        {
            if (movingUntil.TryGetValue(k, out var until) && now < until)
            {
                if (placed.TryGetValue(k, out var mv)) { if (mv.At != at) movingUntil[k] = now + MovingFor; placed.Remove(k); dirty = true; }
                continue;
            }
            var wasMoving = movingUntil.Remove(k);
            if (placed.TryGetValue(k, out var pl))
            {
                if (pl.At != at || !string.Equals(pl.Path, path, StringComparison.OrdinalIgnoreCase))
                {
                    movingUntil[k] = now + MovingFor;
                    placed.Remove(k); dirty = true;
                    continue;
                }
                if (pl.Hold) { pl.Hold = false; dirty = true; }
            }
            else
            {
                pl = new Placed { Path = path, At = at, Hold = wasMoving };
                if (pieceCache.TryGetValue((path, at), out var cached))
                {
                    // 之前已经烘好的同一块部件：直接复用，不排队、不等待、不进 unread。
                    pl.Piece = cached.Piece; pl.Built = true; pl.Hold = false;
                    pieceCache[(path, at)] = (cached.Piece, now);
                }
                placed[k] = pl;
                dirty = true;
            }
            pl.Seen = now; pl.Near = near; pl.C = c; pl.R = r; pl.BMin = bmin; pl.BMax = bmax;
            if (!pl.Built)
            {
                waiting++;
                if (!pl.Asked && !pl.Hold) { pl.Asked = true; jobs.Enqueue((gen, k, path, at, false)); }
            }
        }
        List<nint>? gone = null;
        foreach (var (k, pl) in placed) if (pl.Seen != now) (gone ??= new List<nint>()).Add(k);
        if (gone != null) { foreach (var k in gone) placed.Remove(k); dirty = true; }
        if (movingUntil.Count > 0)
        {
            gone = null;
            foreach (var (k, until) in movingUntil) if (now >= until + MovingFor) (gone ??= new List<nint>()).Add(k);
            if (gone != null) foreach (var k in gone) movingUntil.Remove(k);
        }
        if (spheres.Count > 4096)
        {
            gone = null;
            foreach (var (k, s) in spheres) if (now - s.Seen > 30_000) (gone ??= new List<nint>()).Add(k);
            if (gone != null) foreach (var k in gone) spheres.Remove(k);
        }
        Parts = want.Count; Waiting = waiting;
        WalkMs = (float)Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
        return true;
    }

    private void Publish()
    {
        dirty = false;
        var all = new List<Placed>(placed.Values);
        all.Sort((a, b) => a.Near.CompareTo(b.Near));
        var list = new List<GroundPiece>();
        var boxes = new List<float>();
        long bytes = 0;
        int over = 0, wide = 0;
        foreach (var pl in all)
        {
            pl.Over = false;
            if (pl.Built && pl.Piece == null) continue;
            if (pl.Built && bytes + pl.Piece!.Bytes <= MaxPieceBytes)
            {
                bytes += pl.Piece.Bytes; list.Add(pl.Piece); wide = Math.Max(wide, pl.Piece.Wide);
                continue;
            }
            if (pl.Built) { pl.Over = true; over++; }
            boxes.Add(pl.BMin.X - 0.15f); boxes.Add(pl.BMax.X + 0.15f);
            boxes.Add(pl.BMin.Z - 0.15f); boxes.Add(pl.BMax.Z + 0.15f);
            boxes.Add(pl.BMin.Y - 0.05f); boxes.Add(pl.BMax.Y + 0.05f);
        }
        set = new GroundSet(list.ToArray(), boxes.ToArray());
        Pieces = list.Count; PieceMb = bytes / 1048576f; LeftOut = over; WideMost = wide;
    }

    private void Work(IDataManager data)
    {
        while (!stopping && jobs.TryDequeue(out var job))
        {
            if (job.Gen != gen) continue;
            GroundPiece? piece = null;
            try
            {
                var m = ModelFor(data, job.Path);
                if (job.BoundsOnly) continue;
                if (m != null && m.Meshes.Count > 0)
                {
                    var world = Matrix4x4.CreateScale(job.At.Scale) * Matrix4x4.CreateFromQuaternion(job.At.Rot) * Matrix4x4.CreateTranslation(job.At.Pos);
                    piece = GroundPiece.Build(m.Meshes, world);
                }
            }
            catch (Exception ex)
            {
                log.Debug($"Slk: the ground from the world's models couldn't place {job.Path}: {ex.Message}");
                if (job.BoundsOnly) continue;
                piece = null;
            }
            done.Enqueue((job.Gen, job.Key, job.Path, job.At, piece));
        }
    }

    private ModelTris? ModelFor(IDataManager data, string path)
    {
        var now = Environment.TickCount64;
        if (models.TryGetValue(path, out var have)) { if (have != null) have.Used = now; return have; }
        ModelTris? m = null;
        var min = new Vector3(float.MaxValue); var max = new Vector3(float.MinValue);
        try
        {
            var mdl = data.GetFile<MdlFile>(path);
            if (mdl != null)
            {
                m = new ModelTris { Used = now };
                var model = new Model(mdl, Model.ModelLod.High, 1);
                var plate = GroundMaterials.IsPlate(path);
                var plateHasGround = false;
                if (plate)
                    foreach (var mesh in model.Meshes)
                        if (mesh?.Types != null && mesh.Vertices != null && mesh.Indices != null && mesh.Indices.Length >= 3)
                            foreach (var t in mesh.Types) if (t is Mesh.MeshType.Main) plateHasGround = true;
                foreach (var mesh in model.Meshes)
                {
                    if (mesh == null || mesh.Vertices == null || mesh.Indices == null || mesh.Indices.Length < 3) continue;
                    bool skip = false, isGround = false, isStandIn = false;
                    if (mesh.Types != null)
                        foreach (var t in mesh.Types)
                        {
                            if (t is Mesh.MeshType.Main) isGround = true;
                            if (t is Mesh.MeshType.Shadow or Mesh.MeshType.TerrainShadow) isStandIn = true;
                            if (t is Mesh.MeshType.Water or Mesh.MeshType.VerticalFog or Mesh.MeshType.LightShaft or Mesh.MeshType.Glass) skip = true;
                        }
                    if (isStandIn && !isGround && (!plate || plateHasGround)) skip = true;
                    if (skip) continue;
                    var kind = MaterialKind(data, mesh.Material);
                    if (kind == 0) continue;
                    var nv = mesh.Vertices.Length;
                    var pos = new float[nv * 3];
                    for (var v = 0; v < nv; v++)
                    {
                        var p = mesh.Vertices[v].Position ?? Vector4.Zero;
                        pos[v * 3] = p.X; pos[v * 3 + 1] = p.Y; pos[v * 3 + 2] = p.Z;
                        var q = new Vector3(p.X, p.Y, p.Z);
                        if (float.IsFinite(q.X + q.Y + q.Z)) { min = Vector3.Min(min, q); max = Vector3.Max(max, q); }
                    }
                    var idx = new uint[mesh.Indices.Length - mesh.Indices.Length % 3];
                    for (var k = 0; k < idx.Length; k++) { var i = mesh.Indices[k]; idx[k] = i < nv ? i : 0u; }
                    m.Meshes.Add((pos, idx, kind == 2));
                    m.Bytes += pos.Length * 4L + idx.Length * 4L;
                }
            }
        }
        catch (Exception ex)
        {
            log.Debug($"Slk: the ground from the world's models couldn't read {path}: {ex.Message}");
            m = null;
        }
        models[path] = m;
        var has = m != null && m.Meshes.Count > 0 && min.X <= max.X;
        modelBounds[path] = has ? (min, max) : (Vector3.Zero, Vector3.Zero);
        if (m != null) modelBytes += m.Bytes;
        if (modelBytes > MaxModelBytes)
        {
            var byAge = new List<(long Used, string Path)>();
            foreach (var (k, v) in models) if (v != null && !ReferenceEquals(v, m)) byAge.Add((v.Used, k));
            byAge.Sort((a, b) => a.Used.CompareTo(b.Used));
            foreach (var (_, k) in byAge)
            {
                if (modelBytes <= MaxModelBytes * 3 / 4) break;
                if (models[k] is { } old) modelBytes -= old.Bytes;
                models.Remove(k);
            }
        }
        return m;
    }

    /// <summary>把模型本地包围盒按摆放位姿变换成世界包围盒 + 包围球（中心 c、半径 r）。</summary>
    private static void WorldBox(Vector3 min, Vector3 max, in Pose at, out Vector3 c, out float r, out Vector3 bmin, out Vector3 bmax)
    {
        var m = Matrix4x4.CreateScale(at.Scale) * Matrix4x4.CreateFromQuaternion(at.Rot) * Matrix4x4.CreateTranslation(at.Pos);
        c = Vector3.Transform((min + max) * 0.5f, m);
        bmin = new Vector3(float.MaxValue); bmax = new Vector3(float.MinValue);
        for (var i = 0; i < 8; i++)
        {
            var p = new Vector3((i & 1) == 0 ? min.X : max.X, (i & 2) == 0 ? min.Y : max.Y, (i & 4) == 0 ? min.Z : max.Z);
            var w = Vector3.Transform(p, m);
            bmin = Vector3.Min(bmin, w); bmax = Vector3.Max(bmax, w);
        }
        r = Vector3.Distance(bmax, bmin) * 0.5f;
        if (!float.IsFinite(r)) { r = 0f; bmin = bmax = at.Pos; }
    }

    private void CachePiece(string path, Pose at, GroundPiece? piece, long now)
    {
        var key = (path, at);
        if (pieceCache.TryGetValue(key, out var old)) pieceCacheBytes -= old.Piece?.Bytes ?? 0;
        pieceCache[key] = (piece, now);
        pieceCacheBytes += piece?.Bytes ?? 0;
        if (pieceCache.Count <= 8 || (pieceCache.Count <= 256 && pieceCacheBytes <= MaxPieceCacheBytes)) return;
        var byAge = new List<(long Used, (string Path, Pose At) Key)>();
        foreach (var (k, v) in pieceCache) byAge.Add((v.Used, k));
        byAge.Sort((a, b) => a.Used.CompareTo(b.Used));
        foreach (var (_, k) in byAge)
        {
            if (pieceCache.Count <= 8) break;
            if (pieceCache.Count <= 256 && pieceCacheBytes <= MaxPieceCacheBytes) break;
            if (pieceCache.Remove(k, out var gone)) pieceCacheBytes -= gone.Piece?.Bytes ?? 0;
        }
    }

    private byte MaterialKind(IDataManager data, Material? mat)
    {
        if (mat == null) return 1;
        var path = mat.ResolvedPath ?? mat.MaterialPath;
        if (string.IsNullOrEmpty(path)) return 1;
        if (materialKind.TryGetValue(path, out var kind)) return kind;
        kind = 1;
        try
        {
            var mf = data.GetFile<MtrlFile>(path);
            if (mf != null)
            {
                var shpk = new Material(mf).ShaderPack ?? "";
                var keys = new List<(uint, uint)>();
                if (mf.ShaderKeys != null) foreach (var k in mf.ShaderKeys) keys.Add((k.Category, k.Value));
                var rule = GroundMaterials.ShadowRule(shpk, keys, id => GroundMaterials.ConstantOf(mf, id));
                kind = rule.Kind == GroundMaterials.CastKind.None ? (byte)0 : rule.Kind == GroundMaterials.CastKind.CutOut ? (byte)2 : (byte)1;
            }
        }
        catch { kind = 1; }
        materialKind[path] = kind;
        return kind;
    }

    /// <summary>Unloading: the worker finished (a moment at most: it stops after the model in hand).</summary>
    public void Stop()
    {
        stopping = true;
        try { worker?.Wait(3000); } catch { }
        set = GroundSet.Empty;
    }
}
