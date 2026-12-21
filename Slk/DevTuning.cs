using System;

namespace Slk;

/// <summary>
/// Slk（足部 IK）实时调参表。默认值 = 原 Lightwarden Lite 0.9.0.0 的写死常量。
/// 设置窗口「开发者实时调参」每个滑块直接绑这些字段，Plugin.OnTick 每帧写进 IK 模块。
/// </summary>
[Serializable]
public sealed class DevTuning
{
    // ══ 足部 IK · 响应 / 弹簧 / 残差限速 ═══════════════════════════════

    /// <summary>整体接管权重 0→1 的时间常数（秒）。原 const FootPlan.WeightTime。</summary>
    public float WeightTime = 0.2f;
    /// <summary>站定时落脚权重建立时间（秒）。原 FootPlan.PlantTime。</summary>
    public float PlantTime = 0.15f;
    /// <summary>移动时落脚权重建立时间（秒）。原 FootPlan.PlantTimeMoving。</summary>
    public float PlantTimeMoving = 0.05f;
    /// <summary>站定时高度跟踪稳定时间（秒）。原 FootPlan.LevelSettle。</summary>
    public float LevelSettle = 0.2f;
    /// <summary>移动时高度跟踪稳定时间（秒）。原 FootPlan.LevelSettleMoving。</summary>
    public float LevelSettleMoving = 0.07f;
    /// <summary>根地面突变阈值（米）。原 FootPlan.LevelJump。</summary>
    public float LevelJump = 0.02f;
    /// <summary>脚掌俯仰稳定时间（秒）。原 FootPlan.PitchSettle。</summary>
    public float PitchSettle = 0.15f;
    /// <summary>移动时脚掌俯仰稳定时间（秒）。原 FootPlan.PitchSettleMoving。</summary>
    public float PitchSettleMoving = 0.08f;
    /// <summary>躯干下沉弹簧稳定时间（秒）。原 FootPlan.DropSettle。</summary>
    public float DropSettle = 0.2f;
    /// <summary>站→走过渡速度下限（米/秒）。原 FootPlan.StanceSlow。</summary>
    public float StanceSlow = 0.5f;
    /// <summary>站→走过渡速度上限（米/秒）。原 FootPlan.StanceFast。</summary>
    public float StanceFast = 1.5f;
    /// <summary>脚速→刚性 下限（米/秒）。原 FootPlan 里 fast = SmoothStep(0.5, 3.0, Speed)。</summary>
    public float SpeedFastLo = 0.5f;
    /// <summary>脚速→刚性 上限（米/秒）。</summary>
    public float SpeedFastHi = 3.0f;
    /// <summary>脚踝修正弹簧时间常数（秒，ω = 4.74 / 此值）。原 FootIk 里写死的 0.069。越小越硬、越跟手。</summary>
    public float AnkleSpring = 0.069f;
    /// <summary>IK 残差限速 · 大腿（弧度/秒）。原 EaseCorrections 里的 8.6。</summary>
    public float ResidualThigh = 8.6f;
    /// <summary>IK 残差限速 · 膝（弧度/秒）。原 10.5。</summary>
    public float ResidualKnee = 10.5f;
    /// <summary>IK 残差限速 · 脚/裙（弧度/秒）。原 7.5。</summary>
    public float ResidualFoot = 7.5f;
    /// <summary>裙摆二级骨跟随比例（乘在「裙子跟随」主值上）。原 Solve 里写死的 0.5。</summary>
    public float SkirtSecond = 0.5f;

    // ══ 足部 IK · 上限 / 角度 / 门限 ═══════════════════════════════

    /// <summary>最大抬升 = 此系数 × 腿长。原 Solve 里写死的 0.65。</summary>
    public float MaxLiftFactor = 0.65f;
    /// <summary>最大下压 = 此系数 × 腿长。原 Solve 里写死的 0.4。</summary>
    public float MaxDropFactor = 0.4f;
    /// <summary>射线模式脚掌最大俯仰（度）。原 FootPlan.MaxPitch = 0.4363 rad = 25°。</summary>
    public float MaxPitchDeg = 25f;
    /// <summary>精确网格脚掌最大俯仰（度）。原 FootPlan.MaxPitchExact = 0.75 rad ≈ 43°。</summary>
    public float MaxPitchExactDeg = 43f;
    /// <summary>脚掌最大侧倾（度）。原 FootPlan.MaxRoll = 0.2618 rad = 15°。</summary>
    public float MaxRollDeg = 15f;
    /// <summary>侧倾输入上限（法线侧向斜率）。原 FootPlan.SideMax = 0.5774。</summary>
    public float SideMax = 0.5774f;
    /// <summary>站立下沉门限（米）：maxRel - seenUnder &gt; -此值 才允许下压。原非 LowGround 分支写死的 0.05。</summary>
    public float StandGate = 0.05f;
    /// <summary>移动下沉上限占 MaxDrop 的比例。原 FootPlan.WalkDropShare = 0.4。</summary>
    public float WalkDropShare = 0.4f;
    /// <summary>根地面第二意见最大修正（米）。原 FootPlan.SeenUnderMax = 0.25。</summary>
    public float SeenUnderMax = 0.25f;
    /// <summary>下压/抬升夹取倍率（× MaxDrop / × MaxLift）。原 Update 里写死的 1.5。</summary>
    public float DropClampFactor = 1.5f;
    /// <summary>折叠余量下限（× 腿长）。原 Update 里写死的 0.03。</summary>
    public float FoldFloor = 0.03f;
    /// <summary>站姿权重门·踝高比例下限。原 FootPlan 里 SmoothStep(0.10, 0.18, ±Up)。</summary>
    public float UpGateLo = 0.10f;
    /// <summary>站姿权重门·踝高比例上限。</summary>
    public float UpGateHi = 0.18f;
    /// <summary>摆腿抬起门·踝高比例下限。原 SmoothStep(0.25, 0.40, |Up|)。</summary>
    public float WalkUpLo = 0.25f;
    /// <summary>摆腿抬起门·踝高比例上限。</summary>
    public float WalkUpHi = 0.40f;

    // ══ 足部 IK · 地面检测 / 射线 / 写回 ═══════════════════════════

    /// <summary>站立/行走分界速度下限（米/秒）。原 FootIk.StandSpeed = 0.3。</summary>
    public float StandSpeed = 0.3f;
    /// <summary>站立/行走分界速度上限（米/秒）。原 FootIk.WalkSpeed = 1.0。</summary>
    public float WalkSpeed = 1.0f;
    /// <summary>射线起点在根上方的高度（米）。原 FootIk.RayAbove = 0.9。</summary>
    public float RayAbove = 0.9f;
    /// <summary>根射线长度（米）。原 FootIk.RayLength = 1.6。</summary>
    public float RayLength = 1.6f;
    /// <summary>脚/趾射线长度（米）。原 FootIk.FootRayLength = 3.2。</summary>
    public float FootRayLength = 3.2f;
    /// <summary>射线重打 · 水平位移阈值（米）。原 Prepare 里写死的 0.015。</summary>
    public float RayRecheckDh = 0.015f;
    /// <summary>射线重打 · 垂直位移阈值（米）。原 Prepare 里写死的 0.01。</summary>
    public float RayRecheckDy = 0.01f;
    /// <summary>射线缓存最大帧龄。原 Prepare 里写死的 30。</summary>
    public float RayMaxAge = 30f;
    /// <summary>去离群阈值（米，需开启「地面读数去离群」）。原写死的 0.25。</summary>
    public float OutlierThreshold = 0.25f;
    /// <summary>去离群连续容忍帧数。原写死的 8。</summary>
    public float OutlierMaxFrames = 8f;
    /// <summary>腾空判定 · 连续上升阈值（米/帧）。原 Prepare 里写死的 0.025。</summary>
    public float AirUp = 0.025f;
    /// <summary>落地判定 · 回稳阈值（米/帧）。原 Prepare 里写死的 0.015。</summary>
    public float AirDown = 0.015f;
    /// <summary>写入最小修正量（米）：小于此不写骨骼。原 Solve 里写死的 0.002。</summary>
    public float MinShift = 0.002f;
    /// <summary>写入最小俯仰（弧度）。原写死的 0.002。</summary>
    public float MinPitch = 0.002f;
    /// <summary>写入最小侧倾（弧度）。原写死的 0.003。</summary>
    public float MinSide = 0.003f;
    /// <summary>附近其他角色处理上限（个）。原 FootIk.MaxOthers = 10。</summary>
    public float MaxOthers = 10f;
    /// <summary>其他角色搜索范围（米）。原 FootIk.OthersRange = 20。</summary>
    public float OthersRange = 20f;
    /// <summary>站姿判定 · 髋高 / 腿长。原 FootIk.StandingHip = 0.78。</summary>
    public float StandingHip = 0.78f;
    /// <summary>站姿判定 · 踝高偏差 / 腿长。原 FootIk.StandingAnkle = 0.12。</summary>
    public float StandingAnkle = 0.12f;

    // ══ 腿解算（LegIk） ═══════════════════════════════════════════

    /// <summary>软膝起始比例（目标距离 / 腿长）。原 LegIk.SoftFrom = 0.975。</summary>
    public float LegSoftFrom = 0.975f;
    /// <summary>可达上限比例（× 腿长）。原 LegIk.Solve 里写死的 0.9995。</summary>
    public float LegMaxReach = 0.9995f;
    /// <summary>最小可达余量（× 腿长）。原 LegIk.Solve 里写死的 0.002。</summary>
    public float LegMinReachMargin = 0.002f;
    /// <summary>膝盖朝前偏置（× 大腿长）。原 LegIk.Solve 里写死的 0.15。</summary>
    public float LegKneeForward = 0.15f;

    // ══ 精确碰撞网格（FootIk.QueryExactFoot / RefreshExactMesh） ═════

    /// <summary>精确网格收集半边长（米）。原 FootIk.MeshHalf = 1.5。</summary>
    public float MeshHalf = 1.5f;
    /// <summary>最多收集三角形数。原 FootIk.MeshMaxTris = 9000。</summary>
    public float MeshMaxTris = 9000f;
    /// <summary>脚底足迹半宽（米）。原 FootIk.FootHalfWidth = 0.045。</summary>
    public float FootHalfWidth = 0.045f;
    /// <summary>切换平台 · 进入占比。原 FootIk.FootEnterShare = 0.40。</summary>
    public float FootEnterShare = 0.40f;
    /// <summary>切换平台 · 放弃占比。原 FootIk.FootReleaseShare = 0.20。</summary>
    public float FootReleaseShare = 0.20f;
    /// <summary>支撑平面外推高度上限（米）。原 PlaneY 里写死的 0.25。</summary>
    public float PlaneClamp = 0.25f;
    /// <summary>斜坡相邻采样允许高差斜率。原 QueryExactFoot 里写死的 1.15。</summary>
    public float SlopeJoinFactor = 1.15f;
    /// <summary>平面相邻采样允许高差斜率。原 QueryExactFoot 里写死的 0.10。</summary>
    public float FlatJoinFactor = 0.10f;
    /// <summary>平台滞回 · 上次支撑面保鲜帧数。原 QueryExactFoot 里写死的 6。</summary>
    public float ExactHoldFrames = 6f;
    /// <summary>平台滞回 · 高度匹配阈值（米）。原 QueryExactFoot 里写死的 0.12。</summary>
    public float ExactHoldMatch = 0.12f;
    /// <summary>心跳自检间隔（帧）。原 FootIk.ProbeIntervalFrames = 8。</summary>
    public float ProbeIntervalFrames = 8f;
    /// <summary>移动/高度变化时网格刷新间隔（帧）。原 RefreshExactMesh 里写死的 4。</summary>
    public float MeshMoveFrames = 4f;
    /// <summary>静止时网格刷新间隔（帧）。原 RefreshExactMesh 里写死的 30。</summary>
    public float MeshIdleFrames = 30f;
    /// <summary>强制刷新 · 水平位移（米）。原 RefreshExactMesh 里写死的 0.30。</summary>
    public float MeshMoveDist = 0.30f;
    /// <summary>强制刷新 · 高度变化（米）。原 RefreshExactMesh 里写死的 0.20。</summary>
    public float MeshHeightDist = 0.20f;
    /// <summary>算作移动的小位移阈值（米）。原 RefreshExactMesh 里写死的 0.03。</summary>
    public float MeshTinyMove = 0.03f;
    /// <summary>算作移动的小高度阈值（米）。原 RefreshExactMesh 里写死的 0.03。</summary>
    public float MeshTinyHeight = 0.03f;
    /// <summary>收集失败后的冷却帧数。原 RefreshExactMesh 里写死的 15。</summary>
    public float MeshFailCooldown = 15f;

    // ══ 精确踩台阶（Kinesis StepState / StairFoot 移植，默认 = Kinesis 常量） ══

    /// <summary>台阶路径允许的最大单帧高度变化 / 偏移上限（米）。Kinesis TerrainOptions.MaxStep = 0.75。</summary>
    public float StairMaxStep = 0.75f;
    /// <summary>台阶路径垂直偏移弹簧的稳定时间（秒）。Kinesis TerrainOptions.Settle = 0.25。</summary>
    public float StairSettle = 0.25f;
    /// <summary>路径剖面重扫的最小间隔（秒）。Kinesis StepState 写死 .105。</summary>
    public float StairScanInterval = 0.105f;
    /// <summary>踩实判定：脚垫高度低于此值才允许钉住踏面（米）。Kinesis StairFoot 写死 .021。</summary>
    public float StairPinPad = 0.021f;
    /// <summary>摆动判定：脚垫高度高于此值才进入抬脚/下一级踏面预测（米）。Kinesis 写死 .012。</summary>
    public float StairSwingPad = 0.012f;
    /// <summary>抬脚复位阈值：脚垫高过此值视为已离地，重置预测（米）。Kinesis 写死 .046。</summary>
    public float StairLiftPad = 0.046f;
    /// <summary>grounded 淡出起点（米）：脚垫高于此开始收回落脚修正。Kinesis TerrainPose 写死 .028。</summary>
    public float StairGroundLo = 0.028f;
    /// <summary>grounded 淡出终点（米）：脚垫高于此完全视为腾空。Kinesis 写死 .105。</summary>
    public float StairGroundHi = 0.105f;
    /// <summary>钉住时世界锚点允许的最大水平牵引（米，再乘体型）。Kinesis 写死 .042。</summary>
    public float StairAnchorLimit = 0.042f;
    /// <summary>爬坡时骨盆下沉弹簧的稳定时间（秒）。Kinesis TerrainPose 写死 .17。</summary>
    public float StairPelvisTime = 0.17f;
    /// <summary>爬坡时骨盆下沉量 = 此系数 × 腿长（Kinesis 写死 .034）。</summary>
    public float StairPelvisClear = 0.034f;
    /// <summary>走路步态周期缺省值（秒/整周期）。Kinesis 名义值 64/60。</summary>
    public float StairWalkPeriod = 1.0667f;
    /// <summary>跑步步态周期缺省值（秒/整周期）。Kinesis 名义值 40/60。</summary>
    public float StairRunPeriod = 0.6667f;

    /// <summary>Kinesis TerrainOptions.Models：用场景可视模型（WorldGround）取真实踏面，替换碰撞斜坡读数。关 = 退回只打碰撞射线（楼梯会被当斜坡）。</summary>
    public bool StairModels = true;
}
