using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

// A profile owns only the dodge finger. Navigation and other activities are never started here.
internal sealed class BossDodgePolicy : IFramePolicy, IDisposable
{
    private readonly GameScreenReader reader;
    private readonly BossOnsetModel model;
    private readonly BossDodgeTimeline timeline;
    private readonly BossDodgeProfile profile;
    private readonly HayabusaDamageLog? damageLog;
    private readonly HayabusaFrameMotion motion = new();
    private readonly Mat upright = new();
    private readonly object gate = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen? current;
    private BossDodgeObservation observation;
    private long firstFrame;
    private long hitSamplesAccepted, hitSamplesSkipped, hitEvents;

    public BossDodgePolicy(string assets, HayabusaVisionSession vision, BossOnsetModel model,
        BossDodgeProfile profile, bool observeOnly, Action<string> status, bool debugHitLog = false)
    {
        reader = new(assets, player: vision.Player, attacks: vision.Attacks, bossOnly: true);
        this.model = model;
        this.profile = profile;
        damageLog = debugHitLog ? new() : null;
        timeline = new(profile, observeOnly, status, debugHitLog, damageLog);
    }

    public GameScreen? Current { get { lock (gate) return current; } }
    public Task Completion => completion.Task;
    public object Metrics() => timeline.Metrics(damageLog is null ? null : new
    {
        enabled = true, samplesAccepted = Interlocked.Read(ref hitSamplesAccepted),
        samplesSkipped = Interlocked.Read(ref hitSamplesSkipped), events = Interlocked.Read(ref hitEvents)
    });

    public void ReportDebug(Action<BossDodgeDebugEvent> publish) => timeline.ReportDebug(publish);
    public void ReportHits(Action<HayabusaHitEvent> publish) => damageLog?.Report(hit =>
    {
        Interlocked.Increment(ref hitEvents);
        publish(hit);
    });
    public void CompleteHitLog() => damageLog?.Dispose();

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        if (firstFrame == 0) firstFrame = frame.CapturedAt;
        GameScreen screen = reader.ReadMuMu(frame, pixels, upright);
        bool battle = screen.Scene == GameScene.Battle && screen.Advice is not null &&
            motion.Observe(upright, frame.CapturedAt);
        if (damageLog is not null && battle)
        {
            if (damageLog.TryObserve(screen, upright, frame.CapturedAt - firstFrame, false, null))
                Interlocked.Increment(ref hitSamplesAccepted);
            else Interlocked.Increment(ref hitSamplesSkipped);
        }
        string? side = null;
        if (battle && screen.DodgeControls is { } controls && screen.RopeHeight is { } rope &&
            screen.Player is { } player)
        {
            double y = (player.Top + player.Bottom) / 2;
            if (Math.Abs(y - rope) >= 10 && controls.RightUp == (y > rope))
                side = controls.RightUp ? "below" : "above";
        }
        var detections = battle ? model.Read(frame, upright) : [];
        var moveIds = detections.Select(detection => detection.MoveId).Distinct().ToArray();
        BossDodgeMove? move = moveIds.Length == 1 ? profile.Moves.Single(row => row.Id == moveIds[0]) : null;
        observation = new(battle, side, move, moveIds.Length != 0,
            move is null ? null : detections.First(detection => detection.MoveId == move.Id),
            battle ? screen.PlayerPosition : null, battle ? screen.DodgeControls : null,
            battle ? screen.FlashResponse : null, battle ? screen.RopeHeight : null,
            battle ? screen.PlayerVerticalVelocity : null);
        lock (gate) current = screen;
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (frame.CapturedAt - firstFrame >= Qpc.Milliseconds(600_000))
        {
            timeline.Cancel(frame, touch, "本轮达到十分钟时限");
            completion.TrySetResult();
            return;
        }
        timeline.Observe(frame, observation, touch, Qpc.Now);
    }

    public void Dispose()
    {
        damageLog?.Dispose();
        reader.Dispose();
        upright.Dispose();
    }
}

internal readonly record struct BossDodgeObservation(bool Battle, string? Side, BossDodgeMove? Move, bool CuePresent,
    BossOnsetDetection? Detection = null, RopePosition? Position = null, HayabusaDodgeControls? Controls = null,
    HayabusaFlashResponse? FlashResponse = null, int? RopeHeight = null, double? PlayerVerticalVelocity = null);

internal readonly record struct BossDodgeEndpoint(string Action, double Y, double Separation);
internal sealed record BossFlashRayResolution(HayabusaMove? Move, string Reason,
    double? RayY = null, double? RayHalfHeight = null, BossDodgeEndpoint[]? Endpoints = null);

internal sealed record BossDodgeDebugEvent(string Kind, long Frequency, long Generation, long Frame,
    long CapturedQpc, long RecordedQpc)
{
    public string? MoveId { get; init; }
    public string? OnsetClass { get; init; }
    public long CueGeneration { get; init; }
    public long CueFrame { get; init; }
    public long AnchorQpc { get; init; }
    public string? Side { get; init; }
    public float? Confidence { get; init; }
    public PlayerBody? Body { get; init; }
    public int? Step { get; init; }
    public string? Action { get; init; }
    public string? RequestedAction { get; init; }
    public RopePosition? Position { get; init; }
    public bool? RightUp { get; init; }
    public double? StayClearance { get; init; }
    public double? MoveClearance { get; init; }
    public string? GeometrySource { get; init; }
    public string? PredictionMethod { get; init; }
    public int? PlanningHorizonMs { get; init; }
    public int? CueRopeY { get; init; }
    public int? CurrentRopeY { get; init; }
    public double? RayY { get; init; }
    public double? RayHalfHeight { get; init; }
    public BossDodgeEndpoint[]? Endpoints { get; init; }
    public long? TargetQpc { get; init; }
    public long? DueQpc { get; init; }
    public long? DeadlineQpc { get; init; }
    public long? ReleaseQpc { get; init; }
    public long? StartedQpc { get; init; }
    public bool? Accepted { get; init; }
    public bool? Delivered { get; init; }
    public string? Reason { get; init; }
}

// Recognition and execution share the original frame stamp. A late cue never moves the anchor.
internal sealed class BossDodgeTimeline(BossDodgeProfile profile, bool observeOnly, Action<string> status,
    bool debug = false, HayabusaDamageLog? damageLog = null)
{
    private sealed record DebugPress(BossDodgeDebugEvent Submitted, Task<bool> Receipt, TouchDownTiming Down);
    internal const int Finger = 5, SlackMs = 35, RearmMs = 500;
    internal const int FlashPlanningMs = 240;
    private const int DebugCapacity = 128;
    private readonly ConcurrentQueue<BossDodgeDebugEvent>? debugEvents = debug ? new() : null;
    private readonly ConcurrentQueue<DebugPress>? debugPresses = debug ? new() : null;
    private int queuedDebug, queuedPresses;
    private long debugDropped;
    private BossDodgeMove? active;
    private BossDodgeStep[] steps = [];
    private int index;
    private FrameStamp anchor;
    private BossOnsetDetection? onset;
    private int? cueRopeY;
    private long generation, sequence, absentSince;
    private bool armed = true;
    private Task<bool>? receipt;
    private long releaseAt;
    private long triggered, completed, cancelled, delivered;

    public bool Active => active is not null;
    public long Triggered => Interlocked.Read(ref triggered);
    public long Delivered => Interlocked.Read(ref delivered);
    public object Metrics(object? hitLog = null) => new { bossId = profile.BossId, observeOnly, triggered = Triggered,
        completed = Interlocked.Read(ref completed), cancelled = Interlocked.Read(ref cancelled), delivered = Delivered,
        debug = debugEvents is null ? null : new { queued = Volatile.Read(ref queuedDebug),
            pendingReceipts = Volatile.Read(ref queuedPresses), dropped = Interlocked.Read(ref debugDropped) }, hitLog };

    public void ReportDebug(Action<BossDodgeDebugEvent> publish)
    {
        if (debugEvents is null || debugPresses is null) return;
        while (debugPresses.TryPeek(out var press) && press.Receipt.IsCompleted)
        {
            if (!debugPresses.TryDequeue(out press)) continue;
            Interlocked.Decrement(ref queuedPresses);
            bool delivered = press.Receipt.IsCompletedSuccessfully && press.Receipt.Result;
            Record(press.Submitted with { Kind = "pressed", RecordedQpc = Qpc.Now, Delivered = delivered,
                StartedQpc = delivered ? Volatile.Read(ref press.Down.Started) : null });
        }
        while (debugEvents.TryDequeue(out var value))
        {
            Interlocked.Decrement(ref queuedDebug);
            publish(value);
        }
    }

    private void Record(BossDodgeDebugEvent value)
    {
        if (debugEvents is null) return;
        if (Interlocked.Increment(ref queuedDebug) > DebugCapacity)
        {
            Interlocked.Decrement(ref queuedDebug);
            Interlocked.Increment(ref debugDropped);
            return;
        }
        debugEvents.Enqueue(value);
    }

    private BossDodgeDebugEvent Event(string kind, FrameStamp frame, long now, BossDodgeMove? move) =>
        new(kind, Stopwatch.Frequency, frame.Generation, frame.Sequence, frame.CapturedAt, now)
        {
            MoveId = move?.Id, OnsetClass = move?.OnsetClass, CueGeneration = anchor.Generation,
            CueFrame = anchor.Sequence, AnchorQpc = anchor.CapturedAt
        };

    public void Observe(FrameStamp frame, BossDodgeObservation observed, TouchLoop touch, long now)
    {
        if (!touch.IsCurrent(frame)) return;
        if (generation != 0 && generation != frame.Generation)
        {
            Cancel(frame, touch, "触控代次已变化");
            armed = false;
            absentSince = 0;
            sequence = 0;
        }
        generation = frame.Generation;
        if (frame.Sequence <= sequence) return;
        sequence = frame.Sequence;
        if (now < frame.CapturedAt || now - frame.CapturedAt > Qpc.Milliseconds(200))
        {
            Cancel(frame, touch, "识别帧已过期");
            armed = false;
            absentSince = 0;
            return;
        }
        if (!observed.Battle)
        {
            Cancel(frame, touch, "当前战斗画面已变化或停滞");
            armed = false;
            absentSince = 0;
            return;
        }
        if (observed.CuePresent)
            absentSince = 0;
        else
        {
            if (absentSince == 0) absentSince = frame.CapturedAt;
            if (!Active && frame.CapturedAt - absentSince >= Qpc.Milliseconds(RearmMs)) armed = true;
        }
        if (Active && observed.Move is { } next && next.Id != active!.Id)
        {
            Cancel(frame, touch, "识别到不同招式");
            armed = false;
        }
        if (!Active && armed && observed.CuePresent)
        {
            armed = false;
            anchor = frame;
            if (debugEvents is not null)
                Record(Event("cue", frame, now, observed.Move) with { Side = observed.Side,
                    Confidence = observed.Detection?.Confidence, Body = observed.Detection?.Body,
                    Reason = observed.Move is null ? "ambiguous" : observed.Side is null ||
                        observed.Move.StartSide != "either" && observed.Move.StartSide != observed.Side
                        ? "side-unconfirmed" : observeOnly ? "observe-only" : "triggered" });
            if (observed.Move is not { } move)
            {
                status("同时识别到多个起手类别，等待起手消失后重新确认。");
                return;
            }
            if (observed.Side is null || move.StartSide != "either" && move.StartSide != observed.Side)
            {
                status($"{move.Name}起手位置未确认，等待下一次起手。");
                return;
            }
            Interlocked.Increment(ref triggered);
            if (observeOnly)
            {
                status($"只读识别到{move.Name}，计划 {move.Steps.Length} 步；未发送按键。");
                return;
            }
            active = move;
            onset = observed.Detection;
            cueRopeY = observed.RopeHeight ?? observed.Position?.Rope;
            steps = move.Steps.Where(step => step.Action != HayabusaMove.Wait).ToArray();
            index = 0;
            status($"按配置躲避{move.Name}，以起手采集帧为零点，共 {steps.Length} 次按键。");
        }
        if (!Active) return;
        if (receipt is not null)
        {
            if (!receipt.IsCompleted)
            {
                if (now > releaseAt) Cancel(frame, touch, "按键回执超时");
                return;
            }
            if (!receipt.IsCompletedSuccessfully || !receipt.Result)
            {
                Cancel(frame, touch, "触控已拒绝或撤回");
                return;
            }
            if (now < releaseAt) return;
            receipt = null;
            index++;
            Interlocked.Increment(ref delivered);
        }
        if (index == steps.Length)
        {
            if (debugEvents is not null) Record(Event("completed", frame, now, active));
            status($"已执行完{active!.Name}配置按键。");
            active = null;
            onset = null;
            cueRopeY = null;
            Interlocked.Increment(ref completed);
            return;
        }
        BossDodgeStep step = steps[index];
        long target = anchor.CapturedAt + Qpc.Milliseconds(step.OffsetMs);
        long deadline = target + Qpc.Milliseconds(SlackMs);
        if (now > deadline)
        {
            Cancel(frame, touch, "错过相对起手的按键期限");
            return;
        }
        if (target - now > Qpc.Milliseconds(100)) return;
        HayabusaMove action = step.Action;
        BossDodgeDebugEvent? resolutionEvent = null;
        if (action == HayabusaMove.DodgeFlash)
        {
            // Select from the current execution frame, never the earlier onset pose.
            if (now < target) return;
            var ray = active!.FlashGeometry is { } geometry
                ? ResolveFlashRay(observed, geometry, onset, cueRopeY, profile.Model.Confidence) : null;
            var (resolved, reason) = ray is null ? ResolveFlash(observed) : (ray.Move, ray.Reason);
            if (debugEvents is not null)
            {
                resolutionEvent = Event("resolve", frame, now, active) with { Step = index + 1,
                    RequestedAction = nameof(HayabusaMove.DodgeFlash), Action = resolved?.ToString(),
                    Position = observed.Position, RightUp = observed.Controls?.RightUp, TargetQpc = target,
                    StayClearance = ray is null ? observed.FlashResponse?.StayClearance : null,
                    MoveClearance = ray is null ? observed.FlashResponse?.MoveClearance : null,
                    GeometrySource = ray is null ? null : "onset-ray", PredictionMethod = ray is null ? null : "endpoint-heuristic",
                    PlanningHorizonMs = ray is null ? null : FlashPlanningMs,
                    Body = onset?.Body, Confidence = onset?.Confidence, CueRopeY = cueRopeY,
                    CurrentRopeY = observed.Position?.Rope, RayY = ray?.RayY, RayHalfHeight = ray?.RayHalfHeight,
                    Endpoints = ray?.Endpoints, Reason = reason };
                Record(resolutionEvent);
            }
            if (resolved is null)
            {
                Cancel(frame, touch, $"按位置躲闪未发送：{reason}");
                return;
            }
            action = resolved.Value;
            if (action == HayabusaMove.Wait)
            {
                status("当前一闪威胁与角色位置已错开，保持位置。");
                index++;
                return;
            }
        }
        ScreenPoint point = action is HayabusaMove.Jump or HayabusaMove.FlipUp ? new(1090, 630) : new(190, 630);
        long due = Math.Max(target, frame.CapturedAt);
        releaseAt = deadline + Qpc.Milliseconds(step.HoldMs);
        var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var down = debugEvents is not null ? new TouchDownTiming() : null;
        bool accepted = touch.Submit(new(frame, now, releaseAt, Finger, false,
            [new(point.X, point.Y, due, deadline, releaseAt, due <= now, step.HoldMs)], pressed, down));
        if (debugEvents is not null)
        {
            var submitted = (resolutionEvent ?? Event("submit", frame, now, active)) with {
                Kind = "submit", Step = index + 1, Action = action.ToString(), Reason = null,
                RequestedAction = step.Action == HayabusaMove.DodgeFlash ? nameof(HayabusaMove.DodgeFlash) : null,
                Position = observed.Position, RightUp = observed.Controls?.RightUp,
                TargetQpc = target, DueQpc = due, DeadlineQpc = deadline, ReleaseQpc = releaseAt, Accepted = accepted };
            Record(submitted);
            if (accepted)
            {
                damageLog?.TrackPress(action.ToString(), frame, pressed.Task, down!);
                if (Interlocked.Increment(ref queuedPresses) <= DebugCapacity)
                    debugPresses!.Enqueue(new(submitted, pressed.Task, down!));
                else
                {
                    Interlocked.Decrement(ref queuedPresses);
                    Interlocked.Increment(ref debugDropped);
                }
            }
        }
        if (!accepted)
        {
            Cancel(frame, touch, "触控计划未获接纳");
            return;
        }
        receipt = pressed.Task;
    }

    internal static (HayabusaMove? Move, string Reason) ResolveFlash(BossDodgeObservation observed)
    {
        if (!ConfirmedPlayer(observed)) return (null, "player-state-unconfirmed");
        if (observed.FlashResponse is not { } response) return (null, "threat-unconfirmed");
        return (response.Move, response.Reason);
    }

    private static bool ConfirmedPlayer(BossDodgeObservation observed)
    {
        if (observed.Position is not { } player || observed.Controls is not { } controls ||
            !double.IsFinite(player.X) || !double.IsFinite(player.Y) || Math.Abs(player.Y - player.Rope) < 10 ||
            controls.RightUp != player.Below)
            return false;
        return !(player.Below ? player.Airborne || player.Grounded : player.Airborne == player.Grounded);
    }

    internal static BossFlashRayResolution ResolveFlashRay(BossDodgeObservation observed, BossFlashGeometry geometry,
        BossOnsetDetection? frozen, int? cueRope, float minimumConfidence)
    {
        if (!ConfirmedPlayer(observed)) return new(null, "player-state-unconfirmed");
        var player = observed.Position!.Value;
        if (player.Airborne && observed.PlayerVerticalVelocity is null ||
            observed.PlayerVerticalVelocity is { } velocity && !double.IsFinite(velocity))
            return new(null, "player-state-unconfirmed");
        if (frozen is not { } detection || !float.IsFinite(detection.Confidence) ||
            detection.Confidence < minimumConfidence || detection.Confidence > 1 || cueRope is not { } rope ||
            rope is < 0 or > FrameLoop.Height || !float.IsFinite(detection.Body.Top) ||
            !float.IsFinite(detection.Body.Bottom) || !float.IsFinite(detection.Body.Left) ||
            !float.IsFinite(detection.Body.Right) || detection.Body.Width <= 0 || detection.Body.Height <= 0)
            return new(null, "onset-geometry-unconfirmed");
        double scale = FrameLoop.Height / (double)geometry.ReferenceHeight;
        double rayY = (detection.Body.Top + detection.Body.Bottom) / 2 + geometry.OffsetY * scale - rope + player.Rope;
        double halfHeight = geometry.HalfHeight * scale;
        HayabusaMove[] actions = player.Below ? [HayabusaMove.Wait, HayabusaMove.FlipUp] : player.Airborne
            ? [HayabusaMove.Wait, HayabusaMove.Drop] : [HayabusaMove.Wait, HayabusaMove.Jump, HayabusaMove.FlipDown];
        // This compares completed poses after reaction + flip time, not the swept path or an observed hitbox.
        var predictions = actions.Select(move =>
        {
            double y = HayabusaGuidance.PredictMotionY(player, observed.PlayerVerticalVelocity ?? 0, move, FlashPlanningMs / 1000d);
            return (Move: move, Endpoint: new BossDodgeEndpoint(move.ToString(), y, Math.Abs(y - rayY) - halfHeight - 24));
        }).ToArray();
        var wait = predictions[0];
        var best = predictions.MaxBy(item => item.Endpoint.Separation);
        HayabusaMove? selected = wait.Endpoint.Separation >= 0 ? HayabusaMove.Wait :
            best.Endpoint.Separation >= 0 && best.Endpoint.Separation > wait.Endpoint.Separation + .02 ? best.Move : null;
        return new(selected, selected == HayabusaMove.Wait ? "already-safe" : selected is null ? "unsafe-response" :
            player.Below ? "below" : player.Airborne ? "airborne" : "grounded", rayY, halfHeight,
            predictions.Select(item => item.Endpoint).ToArray());
    }

    public void Cancel(FrameStamp frame, TouchLoop touch, string reason)
    {
        if (active is null) return;
        if (debugEvents is not null) Record(Event("cancel", frame, Qpc.Now, active) with { Reason = reason });
        active = null;
        onset = null;
        cueRopeY = null;
        steps = [];
        receipt = null;
        armed = false;
        touch.Revoke(frame, Finger);
        Interlocked.Increment(ref cancelled);
        status($"已撤回剩余配置按键：{reason}。");
    }
}
