using System;
using Newtonsoft.Json;

namespace Slk;

/// <summary>
/// Slk 配置：只含足部 IK（原 Lightwarden Lite 的 IK 部分独立出来）。
/// Dev 是开发版实时调参表，默认值 = 原写死常量。
/// </summary>
[Serializable]
public sealed class Configuration : Dalamud.Configuration.IPluginConfiguration
{
    public int Version { get; set; } = 1;

    public bool ShowHud = true;

    public bool EnableFootIk = true;
    public bool FootIkOthers = true;
    public bool FootIkWalk = true;
    public float FootIkSkirt = 0.7f;
    public bool FootIkEmotes = true;
    public bool FootIkRoll = true;
    public bool FootIkSoftKnee = true;
    public float FootIkDebugBoost = 1f;
    public float FootIkResponse = 1f;
    public bool FootIkRayFilter = false;
    public bool FootIkRootSeen = false;
    public float FootIkLowReachTime = 0.25f;
    public bool FootIkScanPreview = true;
    public bool FootIkExactMesh = true;

    public DevTuning Dev = new DevTuning();
}
