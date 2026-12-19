using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace LightwardenLite.Character;

/// <summary>
/// 足部 IK 的游戏内扫描预览：
///   - 精确网格：直接绘出游戏 BGCollision 场景里角色周围的真实地面三角形（与 IK 用的是同一份缓存），
///     高度按相对逻辑脚平面编码：蓝=低、绿=逻辑平面、橙=高；
///   - 脚底 12 点足迹：亮绿 = 当前支撑面的采样点；青/紫圆点 = 左右脚拟合平面在踝/趾处的落点；
///   - 五条真实 IK 射线（原始读数，和精确网格对照）；
///   - 精确网格不可用时回退为 9×9 射线采样网格。
/// 只读数据并画 ImGui，不写游戏状态。
/// </summary>
internal sealed unsafe partial class FootIk
{
    private const int ScanN = 9;
    private const float ScanStep = 0.25f;
    private const int MaxPreviewTris = 2400;
    private readonly Vector3[] scanPoints = new Vector3[ScanN * ScanN];
    private readonly bool[] scanValid = new bool[ScanN * ScanN];
    private Vector3 scanOrigin;
    private long scanUpdatedAt;
    private int scanHits;
    private bool scanPreview;

    // 给 UI 线程的精确网格快照（TickScan 在框架线程更新）
    private readonly Vector3[] previewTriVerts = new Vector3[MaxPreviewTris * 3];
    private int previewTriCount;
    private bool previewMeshValid;
    private long previewMeshSeq;
    private float previewMeshMs;
    private float previewPosY;
    private readonly Vector3[] previewFootPts = new Vector3[2 * FootSamples];
    private readonly bool[] previewFootValid = new bool[2 * FootSamples];
    private readonly bool[] previewFootPicked = new bool[2 * FootSamples];
    private readonly Vector3[] previewHeel = new Vector3[2];
    private readonly Vector3[] previewToe = new Vector3[2];
    private readonly bool[] previewFootOk = new bool[2];
    private readonly int[] previewFootHits = new int[2];

    internal void TickScan(bool enabled)
    {
        scanPreview = enabled;
        if (!enabled) return;
        var now = Environment.TickCount64;
        if (now - scanUpdatedAt < 100) return;
        scanUpdatedAt = now;

        Chara? c = null;
        lock (gate)
        {
            if (chars.TryGetValue((nint)player, out var found) && found.HavePreview) c = found;
            if (c == null) return;

            previewMeshValid = groundMeshValid && groundTriCount > 0;
            previewMeshSeq = groundMeshSeq;
            previewMeshMs = (float)groundMeshMs;
            previewPosY = LastPosY;

            var n = 0;
            if (previewMeshValid)
            {
                for (var i = 0; i < groundTriCount && n < MaxPreviewTris; i++)
                {
                    var t = groundTris[i];
                    if (!t.Walkable) continue;
                    previewTriVerts[n * 3] = t.A;
                    previewTriVerts[n * 3 + 1] = t.B;
                    previewTriVerts[n * 3 + 2] = t.C;
                    n++;
                }
            }
            previewTriCount = n;

            for (var f = 0; f < 2; f++)
            {
                previewFootOk[f] = c.ExactUsed && c.ExactFootOk[f];
                previewFootHits[f] = c.ExactHits[f];
                previewHeel[f] = c.ExactHeel[f];
                previewToe[f] = c.ExactToe[f];
                var b = f * FootSamples;
                for (var k = 0; k < FootSamples; k++)
                {
                    previewFootPts[b + k] = c.ExactSamples[b + k];
                    previewFootValid[b + k] = c.ExactSampleValid[b + k];
                    previewFootPicked[b + k] = c.ExactSamplePicked[b + k];
                }
            }
        }

        // 精确网格不可用 → 回退旧的 9×9 射线网格
        if (previewMeshValid) return;
        scanHits = 0;
        var half = (ScanN - 1) * 0.5f;
        for (var z = 0; z < ScanN; z++)
        for (var x = 0; x < ScanN; x++)
        {
            var i = z * ScanN + x;
            var wx = scanOrigin.X + (x - half) * ScanStep;
            var wz = scanOrigin.Z + (z - half) * ScanStep;
            var h = Ray(wx, scanOrigin.Y, wz, out _, FootRayLength);
            scanValid[i] = float.IsFinite(h);
            scanPoints[i] = new Vector3(wx, h, wz);
            if (scanValid[i]) scanHits++;
        }
    }

    public void DrawScan(IGameGui gameGui)
    {
        if (!scanPreview) return;
        var dl = ImGui.GetForegroundDrawList();
        var white = Pack(1f, 1f, 1f, 0.95f);
        var miss = Pack(1f, 0.25f, 0.25f, 0.9f);

        if (previewMeshValid)
        {
            // 精确碰撞三角形：每个三角形半透明填充 + 三边线框。
            for (var i = 0; i < previewTriCount; i++)
            {
                var va = previewTriVerts[i * 3];
                var vb = previewTriVerts[i * 3 + 1];
                var vc = previewTriVerts[i * 3 + 2];
                if (!gameGui.WorldToScreen(va, out var p0)) continue;
                if (!gameGui.WorldToScreen(vb, out var p1)) continue;
                if (!gameGui.WorldToScreen(vc, out var p2)) continue;
                var avg = (va.Y + vb.Y + vc.Y) / 3f;
                var col = HeightColor(avg - previewPosY);
                dl.AddTriangleFilled(p0, p1, p2, WithAlpha(col, 0.10f));
                var ln = WithAlpha(col, 0.55f);
                dl.AddLine(p0, p1, ln, 1f);
                dl.AddLine(p1, p2, ln, 1f);
                dl.AddLine(p2, p0, ln, 1f);
            }
        }
        else
        {
            // 回退：9×9 射线采样网格（每个有效采样点与右、下、右下邻居组成两个三角形）。
            for (var z = 0; z < ScanN - 1; z++)
            for (var x = 0; x < ScanN - 1; x++)
            {
                var i = z * ScanN + x;
                if (!ProjectQuad(gameGui, i, i + 1, i + ScanN, i + ScanN + 1, out var p0, out var p1, out var p2, out var p3)) continue;
                var avg = (scanPoints[i].Y + scanPoints[i + 1].Y + scanPoints[i + ScanN].Y + scanPoints[i + ScanN + 1].Y) * 0.25f;
                var col = HeightColor(avg - scanOrigin.Y);
                var line = WithAlpha(col, 0.42f);
                dl.AddTriangleFilled(p0, p1, p2, WithAlpha(col, 0.16f));
                dl.AddTriangleFilled(p0, p2, p3, WithAlpha(col, 0.16f));
                dl.AddLine(p0, p1, line, 1f);
                dl.AddLine(p1, p3, line, 1f);
                dl.AddLine(p3, p2, line, 1f);
                dl.AddLine(p2, p0, line, 1f);
            }
            for (var i = 0; i < scanPoints.Length; i++)
            {
                if (!scanValid[i])
                {
                    if (gameGui.WorldToScreen(new Vector3(scanPoints[i].X, scanOrigin.Y - 0.7f, scanPoints[i].Z), out var mp))
                    {
                        dl.AddLine(mp + new Vector2(-3f, -3f), mp + new Vector2(3f, 3f), miss, 1.4f);
                        dl.AddLine(mp + new Vector2(3f, -3f), mp + new Vector2(-3f, 3f), miss, 1.4f);
                    }
                    continue;
                }
                if (gameGui.WorldToScreen(scanPoints[i], out var hp))
                    dl.AddCircleFilled(hp, 1.7f, WithAlpha(HeightColor(scanPoints[i].Y - scanOrigin.Y), 0.9f), 8);
            }
        }

        // 脚底 12 点足迹采样：亮绿 = 支撑面采样点，淡白 = 非支撑面，灰叉 = 无碰撞。
        if (previewMeshValid)
        {
            for (var k = 0; k < previewFootPts.Length; k++)
            {
                if (!gameGui.WorldToScreen(previewFootPts[k], out var sp)) continue;
                if (!previewFootValid[k])
                {
                    dl.AddLine(sp + new Vector2(-2f, -2f), sp + new Vector2(2f, 2f), Pack(0.6f, 0.6f, 0.65f, 0.65f), 1f);
                    dl.AddLine(sp + new Vector2(2f, -2f), sp + new Vector2(-2f, 2f), Pack(0.6f, 0.6f, 0.65f, 0.65f), 1f);
                    continue;
                }
                if (previewFootPicked[k])
                    dl.AddCircleFilled(sp, 2.8f, Pack(0.3f, 1f, 0.45f, 1f), 10);
                else
                    dl.AddCircleFilled(sp, 1.5f, Pack(0.85f, 0.9f, 1f, 0.55f), 8);
            }

            // 左右脚拟合平面在踝（跟）/趾处的落点。
            var footCol = new[] { Pack(0.2f, 0.9f, 1f, 1f), Pack(0.9f, 0.4f, 1f, 1f) };
            var footNames = new[] { "左跟", "左趾", "右跟", "右趾" };
            for (var f = 0; f < 2; f++)
            {
                if (!previewFootOk[f]) continue;
                var col = footCol[f];
                var pts = new[] { previewHeel[f], previewToe[f] };
                for (var j = 0; j < 2; j++)
                {
                    if (!gameGui.WorldToScreen(pts[j], out var hp)) continue;
                    dl.AddCircle(hp, 4f, col, 12, 1.8f);
                    dl.AddText(hp + new Vector2(6f, -12f), col, footNames[f * 2 + j]);
                }
                if (gameGui.WorldToScreen(previewHeel[f], out var h0) && gameGui.WorldToScreen(previewToe[f], out var h1))
                    dl.AddLine(h0, h1, WithAlpha(col, 0.8f), 1.6f);
            }
        }

        // 五条真实 IK 射线：根=黄，左跟=青，左趾=绿，右跟=紫，右趾=橙。
        if (chars.TryGetValue((nint)player, out var c) && c.HavePreview)
        {
            var colors = new[]
            {
                Pack(1f, 0.9f, 0.2f, 1f), Pack(0.2f, 0.9f, 1f, 1f), Pack(0.3f, 1f, 0.4f, 1f),
                Pack(0.9f, 0.4f, 1f, 1f), Pack(1f, 0.55f, 0.2f, 1f)
            };
            var names = new[] { "根", "左跟", "左趾", "右跟", "右趾" };
            for (var i = 0; i < 5; i++)
            {
                if (!gameGui.WorldToScreen(c.PreviewRayStart[i], out var a)) continue;
                if (!gameGui.WorldToScreen(c.PreviewRayEnd[i], out var b)) continue;
                var col = c.PreviewRayCached[i] ? WithAlpha(colors[i], 0.35f) : colors[i];
                dl.AddLine(a, b, col, c.PreviewRayCached[i] ? 1f : 1.6f);
                if (c.PreviewRayValid[i])
                {
                    dl.AddCircle(b, 3.5f, col, 10, 1.5f);
                    dl.AddText(b + new Vector2(5f, -12f), white, names[i] + (c.PreviewRayCached[i] ? " 缓存" : ""));
                }
                else
                {
                    dl.AddLine(b + new Vector2(-4f, -4f), b + new Vector2(4f, 4f), miss, 2f);
                    dl.AddLine(b + new Vector2(4f, -4f), b + new Vector2(-4f, 4f), miss, 2f);
                    dl.AddText(b + new Vector2(5f, -12f), miss, names[i] + " MISS");
                }
            }
        }

        // 图例与实时统计。
        var x0 = 18f;
        var y0 = 170f;
        dl.AddRectFilled(new Vector2(x0, y0), new Vector2(x0 + 372f, y0 + 148f), Pack(0.03f, 0.04f, 0.06f, 0.80f), 6f);
        dl.AddText(new Vector2(x0 + 10f, y0 + 8f), white,
            previewMeshValid
                ? "IK 精确碰撞网格（游戏 BGCollision 真实三角形）"
                : "IK 射线扫描预览  9×9 / 0.25 m / 10 Hz（回退）");
        dl.AddText(new Vector2(x0 + 10f, y0 + 29f), Pack(0.25f, 0.55f, 1f, 1f), "蓝=低");
        dl.AddText(new Vector2(x0 + 82f, y0 + 29f), Pack(0.3f, 1f, 0.45f, 1f), "绿=逻辑平面");
        dl.AddText(new Vector2(x0 + 196f, y0 + 29f), Pack(1f, 0.55f, 0.2f, 1f), "橙=高");
        dl.AddText(new Vector2(x0 + 286f, y0 + 29f), Pack(0.95f, 0.95f, 0.7f, 0.9f), "亮绿=支撑采样");
        dl.AddText(new Vector2(x0 + 10f, y0 + 50f), white,
            previewMeshValid
                ? $"三角 {previewTriCount}｜刷新 {previewMeshMs:0.00} ms｜序号 {previewMeshSeq}｜脚 左{(previewFootOk[0] ? previewFootHits[0] + "点" : "射线")} 右{(previewFootOk[1] ? previewFootHits[1] + "点" : "射线")}"
                : $"命中 {scanHits}/{scanPoints.Length}｜根兜底 {LastRootFallback}｜支撑 {(LastSupportPinned < 0 ? "无" : LastSupportPinned == 0 ? "左" : "右")}");
        var actualDrop = LastSubmittedY - LastOffsetBase;
        var dropCol = MathF.Abs(actualDrop - LastDrop) > 0.05f ? Pack(1f, 0.3f, 0.3f, 1f) : Pack(0.3f, 1f, 0.45f, 1f);
        dl.AddText(new Vector2(x0 + 10f, y0 + 71f), dropCol,
            $"躯干 规划 {Mm(LastDrop)} / 实际 {Mm(actualDrop)} mm｜根兜底 {LastRootFallback}｜支撑 {(LastSupportPinned < 0 ? "无" : LastSupportPinned == 0 ? "左" : "右")}");
        dl.AddText(new Vector2(x0 + 10f, y0 + 92f), Pack(0.8f, 0.85f, 0.9f, 1f),
            "/lwlite ik scan off  关闭预览｜/lwlite ik exact off  关精确网格");
    }

    private bool ProjectQuad(IGameGui gameGui, int i0, int i1, int i2, int i3, out Vector2 p0, out Vector2 p1, out Vector2 p2, out Vector2 p3)
    {
        p0 = p1 = p2 = p3 = default;
        if (!scanValid[i0] || !scanValid[i1] || !scanValid[i2] || !scanValid[i3]) return false;
        return gameGui.WorldToScreen(scanPoints[i0], out p0)
            && gameGui.WorldToScreen(scanPoints[i1], out p1)
            && gameGui.WorldToScreen(scanPoints[i2], out p2)
            && gameGui.WorldToScreen(scanPoints[i3], out p3);
    }

    private static uint HeightColor(float delta)
    {
        if (delta < -0.05f) return Pack(0.22f, 0.55f, 1f, 1f);
        if (delta > 0.08f) return Pack(1f, 0.55f, 0.2f, 1f);
        return Pack(0.3f, 1f, 0.45f, 1f);
    }

    private static string Mm(float meters)
        => float.IsFinite(meters) ? (meters * 1000f).ToString("0") : "无";

    private static uint Pack(float r, float g, float b, float a)
        => ImGui.ColorConvertFloat4ToU32(new Vector4(r, g, b, a));

    private static uint WithAlpha(uint col, float alpha)
    {
        var a = (col >> 24) & 0xFF;
        return (col & 0x00FFFFFFu) | ((uint)Math.Clamp((int)(a * alpha), 0, 255) << 24);
    }
}
