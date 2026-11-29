using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

// Runs against the current training or battle screen. Navigation into practice belongs to TrainingProbe.
internal sealed class HayabusaTrial(string assets, HayabusaPlayer player, HayabusaObjectModel attacks,
    bool observeOnly, Action<string> status, Action<object>? timing = null, bool debugHitLog = false) : IFramePolicy, IDisposable
{
    private enum Stage { Waiting, Opening, Boss, Relay, Stalled, Victory, Defeat }
    private sealed record TimedInput(string Board, long Epoch, int Step, long Captured, long Queued, HayabusaTimedTap Tap,
        TouchDownTiming Down);
    private readonly GameScreenReader reader = new(assets, player: player, attacks: attacks, bossOnly: true);
    private readonly BountyBattleReader opening = new(assets);
    private readonly HayabusaTrialView view = new(assets);
    private readonly HayabusaRelayNinjutsu relaySkill = new(assets);
    private readonly HayabusaFrameMotion motion = new();
    private readonly HayabusaDamageLog? damageLog = debugHitLog ? new() : null;
    private readonly HayabusaTimedDodge timedDodge = new();
    private readonly HayabusaSlamOpening groundSlam = new();
    private readonly HayabusaShurikenOpening shuriken = new();
    private readonly BattleMovement movement = new();
    private readonly Mat upright = new();
    private readonly object gate = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen? current;
    private GameScreen screen;
    private Stage stage, previous;
    private int stable;
    private bool ownsBoss, relayed;
    private long elapsed, lastFrame, generation, changedSceneGeneration, lastBossFrame, lastSkill;
    private ScreenPoint? skill;
    private ScreenPoint? relayNinja;
    private Task<bool>? relayPress;
    private FrameStamp timedStart;
    private (FrameStamp Frame, long Anchor, HayabusaTeachingDodge Plan)? teachingOpening;
    private HayabusaTeachingDodge? teachingPlan;
    private HayabusaDodgeControls lastDodgeControls;
    private (FrameStamp Frame, HayabusaAdvice Advice, Task<bool> Pressed)? timedPress;
    private long lastRelayTap;
    private readonly ConcurrentQueue<(string Action, Task<bool> Pressed, TimedInput? Timing)> receipts = new();
    private readonly ConcurrentQueue<object> timingOpenings = new();
    private readonly Dictionary<string, int> actionCounts = new()
    {
        [nameof(HayabusaMove.Jump)] = 0, [nameof(HayabusaMove.FlipUp)] = 0,
        [nameof(HayabusaMove.FlipDown)] = 0, [nameof(HayabusaMove.Drop)] = 0,
        [nameof(HayabusaMove.Roll)] = 0, [nameof(HayabusaMove.Weapon)] = 0, ["Ninjutsu"] = 0,
        [nameof(HayabusaMove.RecoverRope)] = 0,
        ["FreeRelay"] = 0
    };
    private bool publishedActions;

    public Task Completion => completion.Task;
    public GameScreen? Current { get { lock (gate) return current; } }

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        if (lastFrame != 0 && (generation == frame.Generation || changedSceneGeneration == frame.Generation))
            elapsed += Math.Max(0, frame.CapturedAt - lastFrame);
        else
        {
            stable = 0;
            lastBossFrame = 0;
            lastSkill = 0;
            ownsBoss = false;
            motion.Reset();
            opening.Reset();
        }
        generation = frame.Generation;
        lastFrame = frame.CapturedAt;
        screen = reader.ReadMuMu(frame, pixels, upright);
        var boss = screen.Advice is not null;
        if (!observeOnly && boss)
        {
            var slam = groundSlam.Read(frame, upright, rgba: true);
            long? wall = shuriken.Read(screen);
            if (!timedDodge.Active)
            {
                if (slam is not null) teachingOpening = (frame, frame.CapturedAt, slam);
                else if (wall is { } anchor) teachingOpening = (frame, anchor, HayabusaTeachingDodge.Shuriken4);
            }
        }
        if (!boss && frame.CapturedAt - lastBossFrame >= Qpc.Milliseconds(150)) groundSlam.Reset();
        if (screen.DodgeControls is { } controls) lastDodgeControls = controls;
        ownsBoss |= boss;
        if (screen.Scene is GameScene.TrainingSetup or GameScene.Home) ownsBoss = false;
        stage = Stage.Waiting;
        skill = null;
        relayNinja = ownsBoss && !boss && screen.Scene is GameScene.Unknown or GameScene.Battle
            ? view.FreeRelayNinja(upright) : null;
        if (relayNinja.HasValue)
        {
            stage = Stage.Relay;
            relayed = true;
        }
        else if (boss)
        {
            lastBossFrame = frame.CapturedAt;
            stage = Stage.Boss;
        }
        else if (screen.Is(GameScene.Battle))
        {
            if (!ownsBoss && opening.Read(frame, upright).Terrain == BountyTerrain.Ground)
                stage = Stage.Opening;
        }
        else if (screen.Scene is GameScene.Unknown or GameScene.Settlement)
        {
            bool? victory = view.Settlement(upright);
            if (victory.HasValue)
            {
                stage = victory.Value ? Stage.Victory : Stage.Defeat;
                screen = screen with { Scene = GameScene.Settlement };
            }
        }
        if (damageLog is not null && (boss || IsBriefBossOcclusion(frame)))
            damageLog.TryObserve(screen, upright, elapsed, relayed, timedDodge.Active ? teachingPlan : null);
        bool moving = motion.Observe(upright, frame.CapturedAt);
        if (stage is Stage.Boss or Stage.Opening)
        {
            if (!moving) stage = Stage.Stalled;
            else if (!observeOnly && stage == Stage.Boss && screen.Advice is { Point: null } advice &&
                frame.CapturedAt - lastSkill >= Qpc.Milliseconds(125))
            {
                var ninjutsu = opening.ReadNinjutsu(upright, onRope: true, allowWhiteCharge: true);
                skill = ninjutsu.FollowUp;
                if (skill is null && advice.AllowsSkill)
                    skill = ninjutsu.Ready ?? (relayPress is { IsCompletedSuccessfully: true, Result: true }
                        ? relaySkill.FollowUp(upright) ?? HayabusaTrialView.RelayedNinjutsu(upright) : null);
            }
        }
        lock (gate) current = screen;
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (timedPress is { } tap && tap.Pressed.IsCompleted)
        {
            timedPress = null;
            if (tap.Frame.Generation == frame.Generation && tap.Pressed.IsCompletedSuccessfully && tap.Pressed.Result)
                reader.AcceptHayabusaAdvice(screen with { Frame = tap.Frame }, tap.Advice, tap.Pressed);
        }
        if (elapsed >= Qpc.Milliseconds(600_000) || stage is Stage.Victory or Stage.Defeat)
        {
            if (!observeOnly) touch.ChangeScene(frame);
            if (completion.TrySetResult())
                status(stage switch { Stage.Victory => "隼白训练已确认胜利结算。", Stage.Defeat => "隼白训练已确认失败结算。", _ => "隼白训练已到达十分钟时限。" });
            return;
        }
        // A combat effect can obscure the boss portrait for a few frames.
        // Wait for fresh recognition before offering any action.
        if (IsBriefBossOcclusion(frame) && (!timedDodge.Active || timedStart.Generation == frame.Generation))
        {
            RevokePendingTimedTap(frame, touch);
            return;
        }
        if (timedDodge.Active)
        {
            if (stage != Stage.Boss || timedStart.Generation != frame.Generation)
                CancelTimedDodge(frame, touch, "战斗画面变化");
            else if (screen.Formation is { Onset: true, Confidence: >= .90f, Margin: >= .10f } board && board.Id != teachingPlan?.Id)
                CancelTimedDodge(frame, touch, $"切换至{board.Name}");
        }
        if (stage != previous)
        {
            stable = 0;
            previous = stage;
            if (!observeOnly)
            {
                movement.Stop(frame, touch);
                if (touch.ChangeScene(frame)) changedSceneGeneration = frame.Generation + 1;
            }
            status(stage switch { Stage.Boss => "已识别隼白战斗。", Stage.Opening => "已识别训练开场跑道。",
                Stage.Relay => "已识别单人训练免费接力。",
                Stage.Stalled => "战斗画面停滞，等待画面更新。", _ => "等待隼白训练画面。" });
            return;
        }
        if (stage == Stage.Relay)
        {
            if (!observeOnly && relayNinja is { } ninja &&
                (relayPress is null || relayPress.IsCompleted) &&
                frame.CapturedAt - lastRelayTap >= Qpc.Milliseconds(350) &&
                TapAction("FreeRelay", ninja, touch, finger: 3, holdMs: 70) is { } pressed)
            {
                // A touch-down may be delivered during the portrait entrance animation.
                // Retry only when a fresh frame still shows the free choice.
                relayPress = pressed;
                lastRelayTap = frame.CapturedAt;
            }
            return;
        }
        if (observeOnly || stage is not (Stage.Boss or Stage.Opening) || ++stable < (stage == Stage.Boss ? 3 : 2))
            return;
        if (stage == Stage.Boss && TryTimedDodge(frame, touch)) return;
        if (stage == Stage.Boss && screen.Advice is { Point: { } target } advice)
        {
            int finger = advice.Move == HayabusaMove.Weapon ? 4 : 5;
            if (TapAction(advice.Move.ToString(), target, touch, finger, holdMs: 25) is { } pressed)
                reader.AcceptHayabusaAdvice(screen, advice, pressed);
            return;
        }
        if (stage == Stage.Opening) movement.GroundSkate(frame, touch);
        if (skill is { } cast && TapAction("Ninjutsu", cast, touch, finger: 3, holdMs: 15) is not null)
            lastSkill = frame.CapturedAt;
    }

    private bool IsBriefBossOcclusion(FrameStamp frame) => stage == Stage.Waiting && previous == Stage.Boss && ownsBoss &&
        screen.Scene is GameScene.Unknown or GameScene.Battle && frame.CapturedAt - lastBossFrame < Qpc.Milliseconds(150);

    private bool TryTimedDodge(FrameStamp frame, TouchLoop touch)
    {
        long now = Qpc.Now;
        if (!timedDodge.Active)
        {
            if (teachingOpening is not { } opening || opening.Frame.Generation != frame.Generation ||
                now - opening.Frame.CapturedAt > Qpc.Milliseconds(125) || screen.DodgeControls is not { RightUp: false })
                return false;
            if (opening.Plan == HayabusaTeachingDodge.Shuriken4 && (screen.Player is not { } player ||
                screen.RopeHeight is not { } rope || (player.Top + player.Bottom) / 2 > rope - 10)) return false;
            teachingOpening = null;
            timedStart = frame;
            teachingPlan = opening.Plan;
            var steps = teachingPlan.Steps;
            long anchor = Math.Max(opening.Anchor, now - Qpc.Milliseconds(steps[0].OffsetMs));
            timedDodge.Start(frame, frame.Sequence, anchor, steps);
            if (timing is not null)
                timingOpenings.Enqueue(new { kind = "opening", board = teachingPlan.Id, epoch = frame.Sequence,
                    frequency = Stopwatch.Frequency, cueQpc = opening.Anchor, confirmedQpc = opening.Frame.CapturedAt,
                    decidedQpc = now, anchorQpc = anchor });
            status($"按教学时序躲避{teachingPlan.Name}，共 {steps.Length} 次按键，跨度 {steps[^1].OffsetMs - steps[0].OffsetMs} 毫秒。");
        }
        if (timedDodge.Next(frame, timedStart.Sequence, now) is { } tap)
        {
            // Button semantics can change under the press animation. The physical
            // positions stay fixed for the confirmed battle and board generation.
            var advice = lastDodgeControls.DodgeMove(tap.Move);
            if (advice.Point is { } point)
            {
                var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var down = timing is not null || damageLog is not null ? new TouchDownTiming() : null;
                if (tap.Submit(frame, point, touch, pressed, down))
                {
                    string action = advice.Move.ToString();
                    TimedInput? sample = timing is null ? null : new(teachingPlan!.Id, timedStart.Sequence, timedDodge.StepNumber,
                        frame.CapturedAt, now, tap, down!);
                    receipts.Enqueue((action, pressed.Task, sample));
                    if (down is not null) damageLog?.TrackPress(action, frame, pressed.Task, down);
                    timedDodge.Submitted(tap, pressed.Task);
                    timedPress = (frame with { CapturedAt = Math.Max(now, tap.Due) }, advice, pressed.Task);
                }
            }
        }
        if (!timedDodge.Active)
        {
            if (timedDodge.Completed) status($"已完成{teachingPlan?.Name}教学时序。");
            else CancelTimedDodge(frame, touch, "按键窗口超时");
        }
        return true;
    }

    private void CancelTimedDodge(FrameStamp frame, TouchLoop touch, string reason)
    {
        timedDodge.Cancel();
        timedPress = null;
        touch.Revoke(frame, HayabusaTimedTap.Finger);
        status($"已撤回教学躲避剩余按键。{reason}。");
    }

    private void RevokePendingTimedTap(FrameStamp frame, TouchLoop touch)
    {
        if (timedPress is { Pressed.IsCompleted: false }) touch.Revoke(frame, HayabusaTimedTap.Finger);
    }

    private Task<bool>? TapAction(string action, ScreenPoint point, TouchLoop touch, int finger, int holdMs)
    {
        var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timing = damageLog is not null && finger == HayabusaTimedTap.Finger ? new TouchDownTiming() : null;
        if (!screen.TapAt(point, touch, finger, holdMs, pressed, timing)) return null;
        receipts.Enqueue((action, pressed.Task, null));
        if (timing is not null) damageLog?.TrackPress(action, screen.Frame, pressed.Task, timing);
        return pressed.Task;
    }

    public void ReportHits(Action<HayabusaHitEvent> publish) => damageLog?.Report(publish, status);
    public void CompleteHitLog() => damageLog?.Dispose();

    // Called from the control thread and command handler, including after the pause/release barrier.
    public void ReportActionCounts(Action<Dictionary<string, int>> publish)
    {
        lock (actionCounts)
        {
            while (timingOpenings.TryDequeue(out var opening)) timing?.Invoke(opening);
            bool changed = !publishedActions;
            while (receipts.TryPeek(out var next) && next.Pressed.IsCompleted)
            {
                receipts.TryDequeue(out _);
                bool delivered = next.Pressed.IsCompletedSuccessfully && next.Pressed.Result;
                if (next.Timing is { } sample)
                    timing?.Invoke(new { kind = "tap", board = sample.Board, epoch = sample.Epoch, step = sample.Step,
                        move = next.Action, capturedQpc = sample.Captured, queuedQpc = sample.Queued, dueQpc = sample.Tap.Due,
                        deadlineQpc = sample.Tap.Deadline, startedQpc = delivered ? Volatile.Read(ref sample.Down.Started) : (long?)null, delivered });
                if (!delivered) continue;
                actionCounts[next.Action]++;
                changed = true;
            }
            if (!changed) return;
            publishedActions = true;
            publish(new(actionCounts));
        }
    }

    public void Dispose()
    {
        CompleteHitLog();
        reader.Dispose();
        opening.Dispose();
        view.Dispose();
        relaySkill.Dispose();
        groundSlam.Dispose();
        upright.Dispose();
    }
}

internal sealed class HayabusaTrialView : IDisposable
{
    private readonly Dictionary<string, Mat[]> templates = [];
    private readonly Mat gray = new(), scores = new();

    public HayabusaTrialView(string assets)
    {
        try
        {
            foreach (string name in new[] { "hayabusa-victory", "hayabusa-result-name", "hayabusa-defeat",
                         "hayabusa-shadow-result-name", "hayabusa-training-relay-free" })
            {
                using var original = Cv2.ImRead(Path.Combine(assets, name + ".png"), ImreadModes.Grayscale);
                if (original.Empty()) throw new InvalidDataException($"缺少训练识别模板 {name}。");
                double[] scales = name switch
                {
                    "hayabusa-training-relay-free" => [1],
                    "hayabusa-defeat" or "hayabusa-shadow-result-name" => [1, .9, 1.1],
                    _ => [1, .85, 1.15]
                };
                templates[name] = scales.Select(scale => original.Resize(default, scale, scale)).ToArray();
            }
        }
        catch { Dispose(); throw; }
    }

    public bool? Settlement(Mat rgba)
    {
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        if (Matches("hayabusa-defeat", new(350, 10, 600, 200), .90, 25) &&
            Matches("hayabusa-shadow-result-name", new(240, 240, 420, 160), .90, 25)) return false;
        if (Matches("hayabusa-victory", new(350, 220, 650, 360), .88) &&
            Matches("hayabusa-result-name", new(350, 0, 700, 260), .85)) return true;
        return null;
    }

    public ScreenPoint? FreeRelayNinja(Mat rgba)
    {
        if (!XumiVision.RelayVisible(rgba)) return null;
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        // Require the full training-specific label independently of the shared relay title.
        return Matches("hayabusa-training-relay-free", new(531, 581, 215, 36), .94, 16)
            ? new(442, 350) : null;
    }

    public static ScreenPoint? RelayedNinjutsu(Mat rgba)
    {
        ScreenPoint rope = new(74, 374), upper = new(55, 62);
        if (BountyBattleReader.HasCharge(rgba, rope, 58, allowWhiteCharge: true)) return rope;
        return BountyBattleReader.HasCharge(rgba, upper, 48, allowWhiteCharge: true) ? upper : null;
    }

    private bool Matches(string key, Rect box, double threshold, double? maxError = null)
    {
        using var patch = new Mat(gray, box);
        foreach (Mat template in templates[key])
        {
            if (template.Width > box.Width || template.Height > box.Height) continue;
            Cv2.MatchTemplate(patch, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out var score, out _, out var at);
            if (score < threshold) continue;
            using var candidate = new Mat(patch, new Rect(at, template.Size()));
            if (maxError is null || Cv2.Norm(candidate, template, NormTypes.L1) / template.Total() < maxError) return true;
        }
        return false;
    }

    public void Dispose()
    {
        foreach (var variants in templates.Values)
            foreach (var image in variants) image.Dispose();
        gray.Dispose();
        scores.Dispose();
    }
}

internal sealed class HayabusaFrameMotion
{
    private ulong previous;
    private long changed;

    public unsafe bool Observe(Mat image, long now)
    {
        ulong hash = 14695981039346656037UL;
        int channels = image.Channels();
        for (int y = 100; y < 550; y += 8)
        {
            byte* row = (byte*)image.Ptr(y);
            for (int x = 120; x < 1160; x += 8)
            {
                byte* p = row + x * channels;
                uint rgb = (uint)(p[0] | p[1] << 8 | p[2] << 16);
                hash = (hash ^ rgb) * 1099511628211UL;
            }
        }
        if (changed == 0 || previous != hash) changed = now;
        previous = hash;
        return now - changed < Qpc.Milliseconds(250);
    }

    public void Reset() => changed = 0;
}
