using System;
using System.Reflection;

namespace Slk;

/// <summary>
/// Slk 的一套命名预设：主开关 + 全部调参（DevTuning）。
/// 在设置窗口底部「保存为预设」时从当前配置抓取，「应用预设」时整套写回。
/// </summary>
[Serializable]
public sealed class SlkPreset
{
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
    public bool FootIkStairs = true;

    public DevTuning Dev = new();

    public static SlkPreset Capture(Configuration c) => new()
    {
        ShowHud = c.ShowHud,
        EnableFootIk = c.EnableFootIk,
        FootIkOthers = c.FootIkOthers,
        FootIkWalk = c.FootIkWalk,
        FootIkSkirt = c.FootIkSkirt,
        FootIkEmotes = c.FootIkEmotes,
        FootIkRoll = c.FootIkRoll,
        FootIkSoftKnee = c.FootIkSoftKnee,
        FootIkDebugBoost = c.FootIkDebugBoost,
        FootIkResponse = c.FootIkResponse,
        FootIkRayFilter = c.FootIkRayFilter,
        FootIkRootSeen = c.FootIkRootSeen,
        FootIkLowReachTime = c.FootIkLowReachTime,
        FootIkScanPreview = c.FootIkScanPreview,
        FootIkExactMesh = c.FootIkExactMesh,
        FootIkStairs = c.FootIkStairs,
        Dev = CloneDev(c.Dev ?? new DevTuning()),
    };

    public void ApplyTo(Configuration c)
    {
        c.ShowHud = ShowHud;
        c.EnableFootIk = EnableFootIk;
        c.FootIkOthers = FootIkOthers;
        c.FootIkWalk = FootIkWalk;
        c.FootIkSkirt = FootIkSkirt;
        c.FootIkEmotes = FootIkEmotes;
        c.FootIkRoll = FootIkRoll;
        c.FootIkSoftKnee = FootIkSoftKnee;
        c.FootIkDebugBoost = FootIkDebugBoost;
        c.FootIkResponse = FootIkResponse;
        c.FootIkRayFilter = FootIkRayFilter;
        c.FootIkRootSeen = FootIkRootSeen;
        c.FootIkLowReachTime = FootIkLowReachTime;
        c.FootIkScanPreview = FootIkScanPreview;
        c.FootIkExactMesh = FootIkExactMesh;
        c.FootIkStairs = FootIkStairs;
        c.Dev = CloneDev(Dev);
    }

    /// <summary>DevTuning 全是 float 字段，用反射逐字段拷贝即可（不共享引用）。</summary>
    private static DevTuning CloneDev(DevTuning src)
    {
        var copy = new DevTuning();
        foreach (var f in typeof(DevTuning).GetFields(BindingFlags.Public | BindingFlags.Instance))
        {
            if (f.FieldType == typeof(float))
                f.SetValue(copy, f.GetValue(src));
        }
        return copy;
    }
}
