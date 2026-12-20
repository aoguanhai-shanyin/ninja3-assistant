using OpenCvSharp;

namespace Ninja3Worker;

internal enum NinjutsuMode { Bounty, Abyss, Oni, Brawl, Race, WarmSnow, Hayabusa }

// Activity code decides when the battle permits a cast. This class owns recognition
// of character sequences, retries and confirmation for every battle HUD.
internal sealed class BattleNinjutsu(NinjutsuMode mode, string? assets = null, BloodShadowLayout? layout = null) : IDisposable
{
    private CharacterNinjutsu? character;
    private Task<bool>? primaryPress, followUpPress;
    private BattleFrameOrder frames;
    private ScreenPoint? relocatedReady;
    private long? readySince;
    private long lastReadyFrame, lastCast, lastFollowUp;
    private int missingFrames;
    private NinjutsuRetry primaryRetry;
    private BlueNinjutsuContinuation blueContinuation;

    private int Finger => mode is NinjutsuMode.Brawl ? 0 : mode is NinjutsuMode.Race ? 5 : 3;
    private bool SinglePrimary => mode is NinjutsuMode.Bounty or NinjutsuMode.WarmSnow or NinjutsuMode.Hayabusa;
    private int Hold => mode is NinjutsuMode.Brawl ? 55 : mode is NinjutsuMode.Hayabusa ? 15 : 20;
    internal bool LowerPrimary => character?.LowerPrimary == true;
    internal bool HasCharacterInput => character?.HasInput == true;
    internal bool AwaitingVisibleBranch(long now) => character?.AwaitingBloodBranch(now) == true;

    internal bool UsesHudFollowUp => character?.UsesHudFollowUp != false;

    internal void ObserveCharacter(Mat rgba, long now)
    {
        if (assets is not null)
            Characters().ObserveNinja(rgba, now);
    }

    private CharacterNinjutsu Characters() => character ??= new(assets!, layout ?? new());

    // All activity HUDs use one primary-charge fallback. Callers keep only
    // their scene evidence (portrait visibility and lower layout).
    internal ScreenPoint? ReadPrimary(Mat rgba, ScreenPoint? ready = null, bool knownLower = false,
        bool includePortrait = true)
    {
        relocatedReady = assets is not null ? Characters().ReadRelocatedPrimary(rgba) : null;
        if (relocatedReady is { } moved) return moved;
        if (ready.HasValue || assets is null) return ready;
        return NinjutsuGauge.FindFull(rgba, LowerPrimary || knownLower, includePortrait) ?? ReadLowerPrimary(rgba);
    }

    internal ScreenPoint? ReadLowerPrimary(Mat rgba)
    {
        var lower = new ScreenPoint(75, 374);
        if (assets is null || !NinjutsuGauge.IsFull(rgba, lower.X, lower.Y, 58)) return null;
        // Some relays move the primary down even on the ground. The icon can
        // belong to an unknown character. Require a bordered, charged icon,
        // and never reinterpret the last continuation as a new primary.
        if (Characters().IsPepper(rgba, lower)) return lower;
        if (lastFollowUp != 0 && Qpc.Now - lastFollowUp < Qpc.Milliseconds(12_000)) return null;
        return NinjutsuGauge.HasArt(rgba, lower.X, lower.Y) ? lower : null;
    }

    internal bool HadRecentHudCast(long capturedAt) =>
        lastCast != 0 && capturedAt - lastCast <= Qpc.Milliseconds(12_000);

    internal void Update(GameScreen screen, TouchLoop touch, ScreenPoint? ready, ScreenPoint? followUp,
        Mat? rgba = null, bool rewardQuotaExhausted = false, Action<string>? status = null, Action<Task<bool>>? submitted = null)
    {
        long previous = frames.Generation;
        if (!screen.Is(GameScene.Battle) || !frames.Advance(screen.Frame, touch)) return;
        if (previous != 0 && previous != screen.Frame.Generation) Reset();
        if (!UsesHudFollowUp) followUp = null;
        long now = Qpc.Now;
        long captured = screen.Frame.CapturedAt;
        if (ready is not null && followUp is null)
        {
            lastReadyFrame = captured;
            missingFrames = 0;
            readySince = rewardQuotaExhausted ? readySince ?? captured : null;
        }
        else if (followUp is not null || captured - lastReadyFrame >= Qpc.Milliseconds(500))
            readySince = null;
        // The quota wait measures observed readiness, even on a slow frame.
        // Only fresh evidence can drive branches, presses or their cancellation.
        if (now - captured > Qpc.Milliseconds(200)) return;
        if (ready is null) primaryRetry.Interrupt();
        bool delay = readySince is { } since && captured - since < Qpc.Milliseconds(10_000);
        int interval = mode is NinjutsuMode.Bounty ? 100 : mode is NinjutsuMode.Race ? 550 : mode is NinjutsuMode.Hayabusa ? 125 : 230;

        // Never replace an unacknowledged press with another action on the
        // same finger. Missing HUD evidence can still revoke the current plan.
        if ((ready.HasValue || followUp.HasValue) && (primaryPress is { IsCompleted: false } ||
            followUpPress is { IsCompleted: false } || character?.HasPendingPress == true)) return;

        if (followUp is null && rgba is not null && assets is not null && (character is not null || ready is not null) &&
            Characters().Update(screen, rgba, touch, delay ? null : ready, status,
                mode, Finger, Hold, relocatedReady.HasValue && relocatedReady == ready, submitted))
            return;

        if (mode == NinjutsuMode.Brawl && primaryPress is { IsCompletedSuccessfully: true, Result: true } &&
            ready is null && followUp is null && now - lastCast >= Qpc.Milliseconds(100))
        {
            status?.Invoke("忍界乱斗忍术点击后，忍术图标已消耗。");
            primaryPress = null;
        }
        if (followUp is { } stage)
        {
            primaryRetry = default;
            if (now - lastFollowUp >= Qpc.Milliseconds(interval) &&
                (mode == NinjutsuMode.Bounty || now - lastCast >= Qpc.Milliseconds(interval)) &&
                blueContinuation.CanPress(rgba, stage, captured, followUpPress, out int remaining) &&
                Submit(screen, touch, stage, Finger, Hold) is { } pressed)
            {
                blueContinuation.Submitted(remaining, captured);
                lastCast = lastFollowUp = now;
                followUpPress = pressed;
                submitted?.Invoke(pressed);
                if (mode == NinjutsuMode.Brawl) primaryPress = pressed;
                status?.Invoke($"已提交忍术连段 ({stage.X},{stage.Y})。");
            }
        }
        else if (ready is { } point)
        {
            bool retry = primaryPress is { IsCompletedSuccessfully: true, Result: true };
            if (delay || mode != NinjutsuMode.Bounty && now - lastCast < Qpc.Milliseconds(interval)) return;
            if (retry && (SinglePrimary || mode == NinjutsuMode.Abyss) &&
                !primaryRetry.Confirmed(rgba, point, captured)) return;
            if (Submit(screen, touch, point, Finger, Hold) is { } pressed)
            {
                if (mode == NinjutsuMode.Abyss && now - lastCast > Qpc.Milliseconds(1000))
                    status?.Invoke($"家族深渊已提交忍术 ({point.X},{point.Y})。");
                else if (mode == NinjutsuMode.WarmSnow)
                    status?.Invoke($"雪落忍界：共用忍术控制器已提交忍术 ({point.X},{point.Y})。");
                primaryRetry.Submitted(point, now, retry);
                primaryPress = pressed;
                lastCast = now;
                submitted?.Invoke(pressed);
            }
        }
        else if (SinglePrimary && primaryPress is not null)
        {
            touch.Revoke(screen.Frame, Finger);
            if (++missingFrames >= 2) primaryPress = null;
        }
        else if (mode != NinjutsuMode.Bounty && now - lastCast >= Qpc.Milliseconds(interval))
            primaryPress = null;
    }

    internal static Task<bool>? Submit(GameScreen screen, TouchLoop touch, ScreenPoint point, int finger, int hold)
    {
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        return screen.TapAt(point, touch, finger, hold, pressed: receipt) ? receipt.Task : null;
    }

    internal void Reset()
    {
        primaryPress = followUpPress = null;
        primaryRetry = default;
        blueContinuation = default;
        relocatedReady = null;
        readySince = null;
        lastReadyFrame = lastCast = lastFollowUp = 0;
        missingFrames = 0;
        character?.Reset();
    }

    internal void Stop(FrameStamp frame, TouchLoop touch)
    {
        if (lastCast != 0 || character?.HasInput == true) touch.Revoke(frame, Finger);
        Reset();
    }

    public void Dispose() => character?.Dispose();
}

// A successful SDK down does not prove consumption. Recheck the same fully
// charged icon on two consecutive fresh frames, without queuing future input.
internal struct NinjutsuRetry
{
    private ScreenPoint target;
    private long next, lastSeen;
    private int attempts;

    internal void Interrupt() => lastSeen = 0;

    internal void Submitted(ScreenPoint point, long now, bool retry, bool hasBranches = false)
    {
        target = point;
        attempts = retry ? Math.Min(attempts + 1, 2) : 0;
        // A character's first stage can remain visible while the branch appears.
        int interval = hasBranches ? 2000 : 1000;
        next = now + Qpc.Milliseconds(Math.Min(4000, interval << attempts));
        lastSeen = 0;
    }

    internal bool Confirmed(Mat? rgba, ScreenPoint point, long captured)
    {
        if (next == 0 || captured < next || rgba is null ||
            Math.Abs(point.X - target.X) > 6 || Math.Abs(point.Y - target.Y) > 6 ||
            !NinjutsuGauge.StillCharged(rgba, point))
        {
            lastSeen = 0;
            return false;
        }
        bool repeat = lastSeen != 0 && captured > lastSeen && captured - lastSeen <= Qpc.Milliseconds(350);
        lastSeen = captured;
        return repeat;
    }
}
