using System;
using System.Collections.Generic;
using Newtonsoft.Json;

namespace LightwardenLite;

/// <summary>
/// lwlite 配置（v16 —— 足部 IK 与台阶平滑已独立为 Slk 插件，本插件只保留太阳/阴影）。
///
/// 只保留两项完全独立、只改游戏自己状态的功能：
///   1. 真实太阳方向（含阴天/黄昏抬升）；
///   2. 太阳阴影图尺寸。
/// Presets 是用户命名保存的多套设置。
/// </summary>
[Serializable]
public sealed class Configuration : Dalamud.Configuration.IPluginConfiguration
{
    public int Version { get; set; } = 16;

    /// <summary>屏幕左上角状态牌。</summary>
    public bool ShowHud = true;

    // ── 真实太阳方向 ────────────────────────────────────────
    public bool EnableTrueSun = true;
    public float SunMinElevation = 15f;
    public float SunAmount = 1f;
    public float SunSmoothSeconds = 0.35f;

    // ── 阴天与黄昏的光方向抬升（原版 Overcast） ──────────────
    public bool EnableOvercastLift = true;
    public float OvercastLiftAmount = 0.6f;
    public float OvercastLeastFromUp = 8f;
    public float DuskLiftStrength;
    public float DuskLiftBand = 20f;

    // ── 阴影图尺寸 ─────────────────────────────────────────
    public bool EnableShadowRes = true;
    public int ShadowSunWidth = 3072;

    /// <summary>命名预设：名字 → 一整套设置。旧配置没有这个字段时反序列化后为 null，访问处用 ??= 兜底。</summary>
    public Dictionary<string, SunPreset> Presets = new();
}
