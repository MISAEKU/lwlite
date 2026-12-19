using System;
using System.Collections.Generic;
using System.Numerics;
using System.Runtime.InteropServices;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using FFXIVClientStructs.FFXIV.Common.Component.BGCollision;

namespace LightwardenLite.Character;

/// <summary>
/// 一格真实碰撞地面三角形（世界空间）。参考 RagdollSystem/AdvancedRagdoll 的
/// <c>WorldCollisionMesh.TryCollectGround</c>：直接读游戏自己的 BGCollision 碰撞场景，
/// 不依赖射线采样网格，因此台阶边沿、围栏沿、斜坡、细梁上的高度与法线都是精确的。
/// </summary>
internal struct GroundTri
{
    public Vector3 A, B, C;
    public Vector3 Normal;
    public float MinX, MaxX, MinY, MaxY, MinZ, MaxZ;
    /// <summary>是否近似水平（法线 Y ≥ 0.5）；可站立的表面。</summary>
    public bool Walkable;
}

/// <summary>
/// 游戏碰撞场景的只读三角形访问 + 精确几何查询。
/// 收集逻辑移植自 RagdollSystem/Animation/WorldCollisionMesh.cs（MPL-2.0）与
/// AdvancedRagdoll/World/CollisionMeshGeometry.cs（MPL-2.0），只保留地面材质过滤。
/// </summary>
internal static unsafe class GroundMesh
{
    public const ulong GroundMaterial = 0x4000;
    public const ulong WaterMaterial = 0x8000;
    private const int MaxNodeDepth = 64;

    [DllImport("kernel32.dll")]
    private static extern void AcquireSRWLockShared(nint* srwLock);
    [DllImport("kernel32.dll")]
    private static extern void ReleaseSRWLockShared(nint* srwLock);

    private static readonly List<Vector3> Scratch = new();

    /// <summary>把 min..max 盒子内、地面材质（含 0x4000）的碰撞三角形追加到 tris。失败返回 false 且不留下半截数据。</summary>
    public static bool TryCollect(Vector3 min, Vector3 max, List<Vector3> tris, int maxTriangles)
    {
        var start = tris.Count;
        var framework = Framework.Instance();
        if (framework == null) return false;
        var module = framework->BGCollisionModule;
        if (module == null || module->ShuttingDown || module->SceneManager == null) return false;

        var ok = true;
        AcquireSRWLockShared(&module->UpdateTaskLock);
        try
        {
            foreach (var wrapper in module->SceneManager->Scenes)
            {
                if (wrapper == null || wrapper->Scene == null || wrapper->Scene->FirstCollider == null) continue;
                foreach (var collider in wrapper->Scene->Colliders)
                {
                    if (collider == null) continue;
                    if ((collider->VisibilityFlags & 1) == 0 || (collider->LayerMask & 1) == 0) continue;
                    AppendCollider(collider, min, max, tris);
                    if ((tris.Count - start) / 3 > maxTriangles) { ok = false; break; }
                }
                if (!ok) break;
            }
        }
        catch { ok = false; }
        finally { ReleaseSRWLockShared(&module->UpdateTaskLock); }

        if (!ok) tris.RemoveRange(start, tris.Count - start);
        return ok;
    }

    /// <summary>把三角形列表转成带法线/包围盒的紧凑数组，剔除退化、竖直面（不可站立）与重复。</summary>
    public static int Build(List<Vector3> verts, Span<GroundTri> dst)
    {
        var n = 0;
        for (var i = 0; i + 2 < verts.Count && n < dst.Length; i += 3)
        {
            var a = verts[i];
            var b = verts[i + 1];
            var c = verts[i + 2];
            if (!float.IsFinite(a.X + a.Y + a.Z + b.X + b.Y + b.Z + c.X + c.Y + c.Z)) continue;
            var cr = Vector3.Cross(b - a, c - a);
            var len = cr.Length();
            if (!(len > 1e-6f)) continue;
            var nrm = cr / len;
            // 游戏网格不保证绕序：先统一法线朝上，再只保留可站立表面（坡度约 60° 以内）；
            // 墙面等陡面直接丢弃，不进入后续查询与预览。
            if (nrm.Y < 0f) nrm = -nrm;
            if (!(nrm.Y > 0.5f)) continue;
            var t = new GroundTri { A = a, B = b, C = c, Normal = nrm, Walkable = true };
            t.MinX = MathF.Min(a.X, MathF.Min(b.X, c.X));
            t.MaxX = MathF.Max(a.X, MathF.Max(b.X, c.X));
            t.MinY = MathF.Min(a.Y, MathF.Min(b.Y, c.Y));
            t.MaxY = MathF.Max(a.Y, MathF.Max(b.Y, c.Y));
            t.MinZ = MathF.Min(a.Z, MathF.Min(b.Z, c.Z));
            t.MaxZ = MathF.Max(a.Z, MathF.Max(b.Z, c.Z));
            dst[n++] = t;
        }
        return n;
    }

    /// <summary>
    /// 从 (x, topY) 竖直向下打一条精确射线穿过三角形，返回最高的命中高度（topY ≥ y ≥ bottomY）。
    /// </summary>
    public static bool CastDown(ReadOnlySpan<GroundTri> tris, float x, float z, float topY, float bottomY,
                                out float hitY, out Vector3 normal, out int hitTri)
    {
        hitY = float.NaN;
        normal = Vector3.UnitY;
        hitTri = -1;
        var best = float.NegativeInfinity;
        for (var i = 0; i < tris.Length; i++)
        {
            var t = tris[i];
            if (!t.Walkable) continue;
            if (t.MinY > topY || t.MaxY < bottomY) continue;
            if (x < t.MinX - 1e-5f || x > t.MaxX + 1e-5f || z < t.MinZ - 1e-5f || z > t.MaxZ + 1e-5f) continue;
            // 竖直射线在 XZ 投影上的重心坐标。
            var ax = t.A.X; var az = t.A.Z;
            var bx = t.B.X; var bz = t.B.Z;
            var cx = t.C.X; var cz = t.C.Z;
            var v0x = bx - ax; var v0z = bz - az;
            var v1x = cx - ax; var v1z = cz - az;
            var den = v0x * v1z - v1x * v0z;
            if (MathF.Abs(den) < 1e-9f) continue;
            var px = x - ax; var pz = z - az;
            var wb = (px * v1z - v1x * pz) / den;
            var wc = (v0x * pz - px * v0z) / den;
            var wa = 1f - wb - wc;
            if (wa < -2e-4f || wb < -2e-4f || wc < -2e-4f) continue;
            var y = wa * t.A.Y + wb * t.B.Y + wc * t.C.Y;
            if (y > topY + 1e-4f || y < bottomY - 1e-4f) continue;
            if (y > best)
            {
                best = y;
                normal = t.Normal;
                hitTri = i;
            }
        }
        if (hitTri < 0) return false;
        hitY = best;
        return true;
    }

    /// <summary>
    /// 在 (x,z) 周围水平半径 radius 的圆盘内找最近的地面高度：优先取与 referenceY 相距不超过 band 的
    /// 最高/最近表面（用于区分高台与下方平台，避免一条穿透边沿的射线把人带到下层）。
    /// </summary>
    public static bool FindNearestLevel(ReadOnlySpan<GroundTri> tris, float x, float z, float referenceY,
                                        float band, out float levelY, out Vector3 normal)
    {
        levelY = float.NaN;
        normal = Vector3.UnitY;
        var bestScore = float.PositiveInfinity;
        var found = false;
        for (var i = 0; i < tris.Length; i++)
        {
            var t = tris[i];
            if (!t.Walkable) continue;
            if (x < t.MinX - 1e-5f || x > t.MaxX + 1e-5f || z < t.MinZ - 1e-5f || z > t.MaxZ + 1e-5f) continue;
            var ax = t.A.X; var az = t.A.Z;
            var bx = t.B.X; var bz = t.B.Z;
            var cx = t.C.X; var cz = t.C.Z;
            var v0x = bx - ax; var v0z = bz - az;
            var v1x = cx - ax; var v1z = cz - az;
            var den = v0x * v1z - v1x * v0z;
            if (MathF.Abs(den) < 1e-9f) continue;
            var px = x - ax; var pz = z - az;
            var wb = (px * v1z - v1x * pz) / den;
            var wc = (v0x * pz - px * v0z) / den;
            var wa = 1f - wb - wc;
            if (wa < -2e-4f || wb < -2e-4f || wc < -2e-4f) continue;
            var y = wa * t.A.Y + wb * t.B.Y + wc * t.C.Y;
            var d = MathF.Abs(y - referenceY);
            if (d > band) continue;
            var score = d + MathF.Abs(y - referenceY) * 0.01f;
            if (score < bestScore)
            {
                bestScore = score;
                levelY = y;
                normal = t.Normal;
                found = true;
            }
        }
        return found;
    }

    // ── 场景遍历（参考 WorldCollisionMesh.AppendCollider） ─────────────────────

    private static void AppendCollider(Collider* collider, Vector3 min, Vector3 max, List<Vector3> tris)
    {
        switch (collider->GetColliderType())
        {
            case ColliderType.Mesh:
            {
                var mesh = (ColliderMesh*)collider;
                if (!mesh->Loaded || mesh->MeshIsSimple || mesh->Mesh == null) return;
                if (!BoxOverlaps(mesh->WorldBoundingBox.Min, mesh->WorldBoundingBox.Max, min, max)) return;
                var pcb = (MeshPCB*)mesh->Mesh;
                if (pcb->RootNode == null) return;
                AppendMeshNode(pcb->RootNode, mesh->World.Row0, mesh->World.Row1, mesh->World.Row2, mesh->World.Row3,
                    collider->ObjectMaterialValue, collider->ObjectMaterialMask, min, max, tris, 0);
                return;
            }
            case ColliderType.Box:
            {
                if (!IsGround(collider->ObjectMaterialValue)) return;
                var box = (ColliderBox*)collider;
                AppendIfNear(tris, min, max, list => AppendBox(list, box->World.Row0, box->World.Row1, box->World.Row2, box->World.Row3));
                return;
            }
            case ColliderType.Cylinder:
            {
                if (!IsGround(collider->ObjectMaterialValue)) return;
                var cylinder = (ColliderCylinder*)collider;
                AppendIfNear(tris, min, max, list => AppendCylinder(list, cylinder->World.Row0, cylinder->World.Row1, cylinder->World.Row2, cylinder->World.Row3));
                return;
            }
            case ColliderType.Sphere:
            {
                if (!IsGround(collider->ObjectMaterialValue)) return;
                var sphere = (ColliderSphere*)collider;
                AppendIfNear(tris, min, max, list => AppendSphere(list, sphere->World.Row0, sphere->World.Row1, sphere->World.Row2, sphere->World.Row3));
                return;
            }
            default:
                return;
        }
    }

    private static ulong EffectiveMaterial(ulong primitive, ulong objectValue, ulong objectMask)
        => objectMask == 0 ? primitive : (primitive & ~objectMask) | objectValue;

    public static bool IsGround(ulong material) => (material & GroundMaterial) == GroundMaterial;
    public static bool IsWater(ulong material) => (material & WaterMaterial) == WaterMaterial;

    private static void AppendIfNear(List<Vector3> tris, Vector3 min, Vector3 max, Action<List<Vector3>> tessellate)
    {
        Scratch.Clear();
        tessellate(Scratch);
        for (var i = 0; i + 2 < Scratch.Count; i += 3)
        {
            if (!TriangleOverlaps(Scratch[i], Scratch[i + 1], Scratch[i + 2], min, max)) continue;
            tris.Add(Scratch[i]);
            tris.Add(Scratch[i + 1]);
            tris.Add(Scratch[i + 2]);
        }
    }

    private static void AppendMeshNode(MeshPCB.FileNode* node, Vector3 row0, Vector3 row1, Vector3 row2, Vector3 row3,
        ulong objectValue, ulong objectMask, Vector3 min, Vector3 max, List<Vector3> tris, int depth)
    {
        if (node == null || depth > MaxNodeDepth) return;

        var lo = new Vector3(float.MaxValue);
        var hi = new Vector3(float.MinValue);
        for (var i = 0; i < 8; i++)
        {
            var corner = new Vector3(
                (i & 1) != 0 ? node->LocalBounds.Max.X : node->LocalBounds.Min.X,
                (i & 2) != 0 ? node->LocalBounds.Max.Y : node->LocalBounds.Min.Y,
                (i & 4) != 0 ? node->LocalBounds.Max.Z : node->LocalBounds.Min.Z);
            var world = Transform(corner, row0, row1, row2, row3);
            lo = Vector3.Min(lo, world);
            hi = Vector3.Max(hi, world);
        }
        if (!BoxOverlaps(lo, hi, min, max)) return;

        var vertexCount = node->NumVertsRaw + node->NumVertsCompressed;
        var primitives = node->PrimitivesPtr;
        for (var i = 0; i < node->NumPrims; i++)
        {
            ref var primitive = ref primitives[i];
            if (primitive.V1 >= vertexCount || primitive.V2 >= vertexCount || primitive.V3 >= vertexCount) continue;
            if (!IsGround(EffectiveMaterial(primitive.Material, objectValue, objectMask))) continue;
            var a = Transform(node->Vertex(primitive.V1), row0, row1, row2, row3);
            var b = Transform(node->Vertex(primitive.V2), row0, row1, row2, row3);
            var c = Transform(node->Vertex(primitive.V3), row0, row1, row2, row3);
            if (!TriangleOverlaps(a, b, c, min, max)) continue;
            tris.Add(a); tris.Add(b); tris.Add(c);
        }

        AppendMeshNode(node->Child1, row0, row1, row2, row3, objectValue, objectMask, min, max, tris, depth + 1);
        AppendMeshNode(node->Child2, row0, row1, row2, row3, objectValue, objectMask, min, max, tris, depth + 1);
    }

    private static Vector3 Transform(Vector3 local, Vector3 row0, Vector3 row1, Vector3 row2, Vector3 row3)
        => row0 * local.X + row1 * local.Y + row2 * local.Z + row3;

    private static bool TriangleOverlaps(Vector3 a, Vector3 b, Vector3 c, Vector3 min, Vector3 max)
    {
        var lo = Vector3.Min(a, Vector3.Min(b, c));
        var hi = Vector3.Max(a, Vector3.Max(b, c));
        return BoxOverlaps(lo, hi, min, max);
    }

    private static bool BoxOverlaps(Vector3 minA, Vector3 maxA, Vector3 minB, Vector3 maxB)
        => minA.X <= maxB.X && maxA.X >= minB.X && minA.Y <= maxB.Y && maxA.Y >= minB.Y && minA.Z <= maxB.Z && maxA.Z >= minB.Z;

    // ── 基本体细分（参考 CollisionMeshGeometry） ───────────────────────────

    private static void AppendBox(List<Vector3> tris, Vector3 r0, Vector3 r1, Vector3 r2, Vector3 r3)
    {
        Span<Vector3> corner = stackalloc Vector3[8];
        for (var i = 0; i < 8; i++)
            corner[i] = Transform(new Vector3((i & 1) != 0 ? 1f : -1f, (i & 2) != 0 ? 1f : -1f, (i & 4) != 0 ? 1f : -1f), r0, r1, r2, r3);
        ReadOnlySpan<byte> faces = stackalloc byte[]
        {
            0, 4, 6, 0, 6, 2, 1, 3, 7, 1, 7, 5, 0, 1, 5, 0, 5, 4,
            2, 6, 7, 2, 7, 3, 0, 2, 3, 0, 3, 1, 4, 5, 7, 4, 7, 6,
        };
        foreach (var idx in faces) tris.Add(corner[idx]);
    }

    private static void AppendCylinder(List<Vector3> tris, Vector3 r0, Vector3 r1, Vector3 r2, Vector3 r3, int segments = 16)
    {
        var top = Transform(Vector3.UnitY, r0, r1, r2, r3);
        var bottom = Transform(-Vector3.UnitY, r0, r1, r2, r3);
        for (var i = 0; i < segments; i++)
        {
            var a0 = 2f * MathF.PI * i / segments;
            var a1 = 2f * MathF.PI * (i + 1) / segments;
            var p0 = new Vector3(MathF.Cos(a0), 0f, MathF.Sin(a0));
            var p1 = new Vector3(MathF.Cos(a1), 0f, MathF.Sin(a1));
            var b0 = Transform(p0 - Vector3.UnitY, r0, r1, r2, r3);
            var b1 = Transform(p1 - Vector3.UnitY, r0, r1, r2, r3);
            var t0 = Transform(p0 + Vector3.UnitY, r0, r1, r2, r3);
            var t1 = Transform(p1 + Vector3.UnitY, r0, r1, r2, r3);
            tris.Add(b0); tris.Add(t0); tris.Add(t1);
            tris.Add(b0); tris.Add(t1); tris.Add(b1);
            tris.Add(top); tris.Add(t1); tris.Add(t0);
            tris.Add(bottom); tris.Add(b0); tris.Add(b1);
        }
    }

    private static void AppendSphere(List<Vector3> tris, Vector3 r0, Vector3 r1, Vector3 r2, Vector3 r3, int rings = 6, int segments = 10)
    {
        Vector3 Point(int ring, int segment)
        {
            var polar = MathF.PI * ring / rings;
            var azimuth = 2f * MathF.PI * segment / segments;
            return Transform(new Vector3(MathF.Sin(polar) * MathF.Cos(azimuth), MathF.Cos(polar), MathF.Sin(polar) * MathF.Sin(azimuth)), r0, r1, r2, r3);
        }
        for (var ring = 0; ring < rings; ring++)
        for (var segment = 0; segment < segments; segment++)
        {
            var a = Point(ring, segment);
            var b = Point(ring, segment + 1);
            var c = Point(ring + 1, segment + 1);
            var d = Point(ring + 1, segment);
            if (ring > 0) { tris.Add(a); tris.Add(b); tris.Add(c); }
            if (ring < rings - 1) { tris.Add(a); tris.Add(c); tris.Add(d); }
        }
    }
}
