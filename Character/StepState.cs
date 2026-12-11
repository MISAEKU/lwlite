using System;

namespace LightwardenLite.Character;

/// <summary>
/// 一个角色的台阶平滑状态。
///
/// 原版 Lightwarden 的 <c>StepState</c>（plugin/StepState.cs，AGPL v3）按行移植。
///
/// 它解决的问题：FF14 里角色上下楼梯时，<c>Position.Y</c> 是**一格一格跳**的
/// （台阶有多高就跳多高），所以整个人像在抽搐。原版把每一跳从画面上"扣掉"，
/// 再用一条临界阻尼弹簧慢慢补回去 —— 于是人是平滑地走上台阶的。
///
/// 它同时是足部 IK 的另一半：IK 算出的 <c>Drop</c>（身体要下沉多少才够得着地面）
/// 通过 <see cref="IkDrop"/> 写进同一个偏移里，IK 才可能"蹲下去"而不是只弯腿。
/// </summary>
internal sealed class StepState
{
    public const float MinStep = 0.1f, MaxSideways = 4f, StairsWindow = 0.35f, FeedTau = 0.3f;
    public const float Sig = 3e-4f;

    public uint EntityId;
    public ushort Index;
    public float LastY, LastX, LastZ;
    public float FrameY;
    public float StepSum;
    public float Vy;
    /// <summary>已经扣掉、还没补回来的高度差（写进 DrawOffset.Y）。</summary>
    public float X, V;
    public float Feed;
    public float FeedNow;
    public float Base;
    public float Written;
    public bool Have;
    public long StepFrame = -100;
    public float StepSize;
    public double StepTime = -100;
    public bool StepCounted;
    public double Interval = 1.0;
    /// <summary>足部 IK 算出的身体下压量；每帧由 IK 写入。</summary>
    public float IkDrop;
    public float GameMoved;
    public long GameMovedFrame = -100;

    public StepState(float x, float y, float z, float baseY)
    {
        LastX = x; LastY = y; LastZ = z; FrameY = y; Base = baseY; Written = baseY;
    }

    public enum Change { None, Moved, Candidate, Jump, Continuous }

    /// <summary>能被当作"一台阶"的最小高度变化。</summary>
    public static float MinStepAt(float frameDt) => MathF.Max(MinStep, 6.5f * frameDt);

    /// <summary>从上次看到的位置移到 (x,y,z) 看起来是什么。</summary>
    public Change Look(float x, float y, float z, float frameDt, float maxStep, long frame, out float dy)
    {
        dy = y - LastY;
        if (dy == 0f && x == LastX && z == LastZ) return Change.None;
        var side = MathF.Sqrt((x - LastX) * (x - LastX) + (z - LastZ) * (z - LastZ));
        var ady = MathF.Abs(dy);
        if (ady > maxStep || side > MaxSideways) return Change.Jump;
        if (ady >= MinStepAt(frameDt) && ady > 3f * MathF.Abs(Vy) * frameDt + 0.05f)
        {
            if (StepFrame == frame - 1 && (dy > 0f) == (StepSize > 0f)) { StepFrame = frame; StepSize = dy; return Change.Continuous; }
            return Change.Candidate;
        }
        return Change.Moved;
    }

    public void Remember(float x, float y, float z) { LastX = x; LastY = y; LastZ = z; }

    public void Drop() { X = 0f; V = 0f; Feed = 0f; }

    /// <summary>吃掉一跳 dy（画面上的高度先不动）。</summary>
    public void Step(float dy, double clock, long frame, float maxStep)
    {
        X = Math.Clamp(X - dy, -maxStep, maxStep);
        StepSum += dy;
        if (clock - StepTime <= StairsWindow && (dy > 0f) == (StepSize > 0f))
        {
            FeedNow += dy + (StepCounted ? 0f : StepSize);
            StepCounted = true;
            Interval = Math.Max(clock - StepTime, 1e-3);
        }
        else StepCounted = false;
        StepFrame = frame; StepSize = dy; StepTime = clock;
    }

    /// <summary>每帧一次（y = 此刻真实高度）。返回 true 表示放弃了追赶（当作跳跃）。</summary>
    public bool Advance(float y, double clock, long frame, float dt, float omega, float maxStep)
    {
        var letGo = false;
        if (float.IsFinite(y))
        {
            var raw = (y - FrameY - StepSum) / dt;
            if (!float.IsFinite(raw)) raw = 0f;
            if (StepFrame == frame - 2 && MathF.Abs(raw) > 1.5f && (raw > 0f) == (StepSize > 0f) && X != 0f) { Drop(); letGo = true; }
            Vy += (Math.Clamp(raw, -60f, 60f) - Vy) * (1f - MathF.Exp(-dt / 0.1f));
            FrameY = y;
        }
        StepSum = 0f;
        var feedTau = FeedNow == 0f && clock - StepTime > 1.5 * Interval ? 0.08f : FeedTau;
        Feed += (FeedNow / dt - Feed) * (1f - MathF.Exp(-dt / feedTau));
        FeedNow = 0f;
        if (MathF.Abs(Feed) < 1e-3f && clock - StepTime > 1.0) Feed = 0f;
        if (X != 0f || V != 0f)
        {
            var rest = 2f * Feed / omega;
            var yy = X - rest;
            var c = V + omega * yy;
            var e = MathF.Exp(-omega * dt);
            X = (yy + c * dt) * e + rest;
            V = (V - omega * c * dt) * e;
            if (StepSize > 0f && X > 0.02f) { X = 0.02f; V = MathF.Min(V, 0f); }
            else if (StepSize < 0f && X < -0.02f) { X = -0.02f; V = MathF.Max(V, 0f); }
            if (MathF.Abs(X) < 0.002f && MathF.Abs(V) < 0.02f && MathF.Abs(Feed) < 0.05f) { X = 0f; V = 0f; }
            if (!float.IsFinite(X) || !float.IsFinite(V)) { X = 0f; V = 0f; }
            X = Math.Clamp(X, -maxStep, maxStep);
        }
        return letGo;
    }

    /// <summary>游戏自己写的偏移（cur = 此刻的 DrawOffset.Y）。</summary>
    public void TakeBase(float cur, long frame)
    {
        if (!Have) { GameMove(cur - Base, frame); Base = cur; }
        else if (MathF.Abs(cur - Written) > 1e-4f) { GameMove(cur - Base, frame); Base = cur; Drop(); Have = false; }
    }

    private void GameMove(float d, long frame)
    {
        if (d == 0f || !float.IsFinite(d)) return;
        if (frame - GameMovedFrame > 2) GameMoved = 0f;
        GameMoved += d;
        GameMovedFrame = frame;
    }

    /// <summary>这一跳 dy 其实游戏已经在它自己的偏移里抵消掉了（两帧内、反方向、2 cm 以内）。</summary>
    public bool GameCancels(float dy, long frame)
    {
        if (frame - GameMovedFrame > 2 || MathF.Abs(GameMoved) < MinStep || MathF.Abs(GameMoved + dy) > 0.02f) return false;
        GameMoved = 0f;
        StepSum += dy;
        return true;
    }

    /// <summary>此刻 DrawOffset.Y 该是多少；null = 别动。</summary>
    public float? ToWrite()
    {
        var t = X + IkDrop;
        if (t == 0f && !Have) return null;
        var w = t == 0f ? Base : Base + t + Sig;
        Written = w;
        Have = t != 0f;
        return w;
    }

    /// <summary>当前偏移里有多少是"我们的"（平滑量 + IK 下压量），给足部 IK 避免重复计算。</summary>
    public float Applied => Have ? Written - Base - Sig : 0f;
}
