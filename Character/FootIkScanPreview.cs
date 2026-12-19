using System;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace LightwardenLite.Character;

/// <summary>
/// 足部 IK 的游戏内扫描预览：9×9 地面网格 + 五条真实 IK 射线。
/// 只读碰撞体并画 ImGui 线框，不写游戏状态；网格每 100 ms 重扫一次。
/// </summary>
internal sealed unsafe partial class FootIk
{
    private const int ScanN = 9;
    private const float ScanStep = 0.25f;
    private readonly Vector3[] scanPoints = new Vector3[ScanN * ScanN];
    private readonly bool[] scanValid = new bool[ScanN * ScanN];
    private Vector3 scanOrigin;
    private long scanUpdatedAt;
    private int scanHits;
    private bool scanPreview;

    internal void TickScan(bool enabled)
    {
        scanPreview = enabled;
        if (!enabled || !chars.TryGetValue((nint)player, out var c) || !c.HavePreview) return;
        var now = Environment.TickCount64;
        if (now - scanUpdatedAt < 100) return;
        scanUpdatedAt = now;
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

        // 网格：每个有效采样点与右、下、右下邻居组成两个三角形。
        // 颜色按相对逻辑脚平面的高度编码：低=蓝，平=绿，高=橙。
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
                dl.AddLine(a, b, col, c.PreviewRayCached[i] ? 1f : 1.8f);
                if (c.PreviewRayValid[i])
                {
                    dl.AddCircle(b, 4f, col, 12, 1.8f);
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
        dl.AddRectFilled(new Vector2(x0, y0), new Vector2(x0 + 320f, y0 + 126f), Pack(0.03f, 0.04f, 0.06f, 0.78f), 6f);
        dl.AddText(new Vector2(x0 + 10f, y0 + 8f), white, "IK 实时扫描预览  9×9 / 0.25 m / 10 Hz");
        dl.AddText(new Vector2(x0 + 10f, y0 + 29f), Pack(0.25f, 0.55f, 1f, 1f), "蓝=低");
        dl.AddText(new Vector2(x0 + 82f, y0 + 29f), Pack(0.3f, 1f, 0.45f, 1f), "绿=逻辑平面");
        dl.AddText(new Vector2(x0 + 196f, y0 + 29f), Pack(1f, 0.55f, 0.2f, 1f), "橙=高");
        dl.AddText(new Vector2(x0 + 10f, y0 + 50f), white,
            $"命中 {scanHits}/{scanPoints.Length}｜根兜底 {LastRootFallback}｜支撑 {(LastSupportPinned < 0 ? "无" : LastSupportPinned == 0 ? "左" : "右")}");
        var actualDrop = LastSubmittedY - LastOffsetBase;
        var dropCol = MathF.Abs(actualDrop - LastDrop) > 0.05f ? Pack(1f, 0.3f, 0.3f, 1f) : Pack(0.3f, 1f, 0.45f, 1f);
        dl.AddText(new Vector2(x0 + 10f, y0 + 71f), dropCol,
            $"躯干 规划 {Mm(LastDrop)} / 实际 {Mm(actualDrop)} mm");
        dl.AddText(new Vector2(x0 + 10f, y0 + 92f), Pack(0.8f, 0.85f, 0.9f, 1f),
            "/lwlite ik scan off  关闭预览");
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
