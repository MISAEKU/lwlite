using System;

namespace LightwardenLite;

/// <summary>
/// lwlite 的一套命名预设：真实太阳 + 阴天/黄昏 + 阴影图 + HUD 开关。
/// 设置窗口底部「保存为预设」时从当前配置抓取，「应用预设」时整套写回。
/// </summary>
[Serializable]
public sealed class SunPreset
{
    public bool ShowHud = true;

    public bool EnableTrueSun = true;
    public float SunMinElevation = 15f;
    public float SunAmount = 1f;
    public float SunSmoothSeconds = 0.35f;

    public bool EnableOvercastLift = true;
    public float OvercastLiftAmount = 0.6f;
    public float OvercastLeastFromUp = 8f;
    public float DuskLiftStrength;
    public float DuskLiftBand = 20f;

    public bool EnableShadowRes = true;
    public int ShadowSunWidth = 3072;

    public static SunPreset Capture(Configuration c) => new()
    {
        ShowHud = c.ShowHud,
        EnableTrueSun = c.EnableTrueSun,
        SunMinElevation = c.SunMinElevation,
        SunAmount = c.SunAmount,
        SunSmoothSeconds = c.SunSmoothSeconds,
        EnableOvercastLift = c.EnableOvercastLift,
        OvercastLiftAmount = c.OvercastLiftAmount,
        OvercastLeastFromUp = c.OvercastLeastFromUp,
        DuskLiftStrength = c.DuskLiftStrength,
        DuskLiftBand = c.DuskLiftBand,
        EnableShadowRes = c.EnableShadowRes,
        ShadowSunWidth = c.ShadowSunWidth,
    };

    public void ApplyTo(Configuration c)
    {
        c.ShowHud = ShowHud;
        c.EnableTrueSun = EnableTrueSun;
        c.SunMinElevation = SunMinElevation;
        c.SunAmount = SunAmount;
        c.SunSmoothSeconds = SunSmoothSeconds;
        c.EnableOvercastLift = EnableOvercastLift;
        c.OvercastLiftAmount = OvercastLiftAmount;
        c.OvercastLeastFromUp = OvercastLeastFromUp;
        c.DuskLiftStrength = DuskLiftStrength;
        c.DuskLiftBand = DuskLiftBand;
        c.EnableShadowRes = EnableShadowRes;
        c.ShadowSunWidth = ShadowSunWidth;
    }
}
