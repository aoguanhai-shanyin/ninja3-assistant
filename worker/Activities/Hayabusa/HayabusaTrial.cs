using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

// TrainingProbe starts forwarding frames after it presses the practice button.
internal sealed class HayabusaTrainingBattle(IHayabusaTrial trial) : IFramePolicy
{
    private FrameStamp previous;
    private long elapsed;
    private bool sawBattle, sawBoss;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        trial.Recognize(frame, pixels);
        if (sawBoss) return;
        if (previous.CapturedAt != 0 && previous.Generation == frame.Generation)
            elapsed += frame.CapturedAt - previous.CapturedAt;
        previous = frame;
        var screen = trial.Current;
        if (screen?.Advice is not null)
            sawBoss = true;
        else if (screen?.Scene == GameScene.Battle && !sawBattle)
        {
            sawBattle = true;
            elapsed = 0;
        }
        else if (elapsed >= Qpc.Milliseconds(sawBattle ? 90_000 : 45_000))
            throw new TimeoutException(sawBattle ? "进入战斗后未确认隼白。" : "点击训练后未确认战斗开场。");
    }

    public void Decide(FrameStamp frame, TouchLoop touch) => trial.Decide(frame, touch);
}

// Runs against the current training or battle screen. Navigation into practice belongs to TrainingProbe.
internal sealed class HayabusaTrial(string assets, HayabusaPlayer player, HayabusaObjectModel attacks,
    bool observeOnly, Action<string> status, Action<object>? timing = null, bool debugHitLog = false) : IHayabusaTrial, IHayabusaSurvivalTraining, IHayabusaLearningTrial
{
    public static IHayabusaTrial Create(string assets, HayabusaPlayer player, HayabusaObjectModel attacks,
        bool observeOnly, Action<string> status, Action<object>? timing, bool debugHitLog) =>
        new HayabusaTrial(assets, player, attacks, observeOnly, status, timing, debugHitLog);

    private enum Stage { Waiting, Opening, Boss, Relay, Stalled, Victory, Defeat }
    private sealed record TimedInput(string Board, long Epoch, int Step, long Captured, long Queued, HayabusaTimedTap Tap,
        TouchDownTiming Down);
    private sealed record ImmediateInput(FrameStamp Frame, ScreenPoint Point, TouchDownTiming Down, bool WeaponRetry);
    private readonly GameScreenReader reader = new(assets, player: player, attacks: attacks, bossOnly: true);
    private readonly BountyBattleReader opening = new(assets);
    private readonly HayabusaTrialView view = new(assets);
    private readonly HayabusaRelayNinjutsu runeButton = new(assets);
    private readonly HayabusaFrameMotion motion = new();
    private readonly HayabusaDamageLog? damageLog = debugHitLog ? new() : null;
    private readonly HayabusaTimedDodge timedDodge = new();
    private readonly HayabusaSlamOpening groundSlam = new();
    private readonly HayabusaShurikenOpening shuriken = new();
    private readonly HayabusaRisingColumn risingColumn = new();
    private HayabusaRisingCue risingCue;
    private long lastRisingPreparation;
    private readonly BattleKernel kernel = new(assets, NinjutsuMode.Hayabusa);
    private readonly Mat upright = new();
    private readonly object gate = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen? current;
    private GameScreen screen;
    private Stage stage, previous;
    private int stable;
    private bool ownsBoss, relayed;
    private long elapsed, lastFrame, generation, changedSceneGeneration, lastBossFrame, lastSkill;
    private (ScreenPoint? Point, bool Primary) skill;
    private long lastPrimary;
    private ScreenPoint? relayNinja;
    private Task<bool>? relayPress;
    private FrameStamp timedStart;
    private (FrameStamp Frame, long Anchor, HayabusaTeachingDodge Plan, double TimeScale)? teachingOpening;
    private HayabusaTeachingDodge? teachingPlan;
    private HayabusaDodgeControls lastDodgeControls;
    private (FrameStamp Frame, HayabusaAdvice Advice, Task<bool> Pressed)? timedPress;
    private long lastRelayTap;
    private long survivalStart;
    private HayabusaLearningControl? learning;
    public void UseLearningControl(HayabusaLearningControl control)
    {
        learning = control;
        reader.LearnedHayabusaDodge = true;
        reader.RetryUnspentHayabusaWeapons = control.RetryUnspentWeapons;
    }
    public void EnableSurvivalTraining()
    {
        survivalStart = Qpc.Now;
        reader.ReserveHayabusaWeapons = true;
    }
    private readonly ConcurrentQueue<(string Action, Task<bool> Pressed, TimedInput? Timing, ImmediateInput? Immediate)> receipts = new();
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
            lastSkill = lastPrimary = 0;
            ownsBoss = false;
            motion.Reset();
            opening.Reset();
        }
        generation = frame.Generation;
        lastFrame = frame.CapturedAt;
        screen = reader.ReadMuMu(frame, pixels, upright);
        var boss = screen.Advice is not null;
        risingCue = default;
        if (!observeOnly && boss && learning is null)
        {
            var slam = groundSlam.Read(frame, upright, rgba: true);
            long? wall = shuriken.Read(screen);
            risingCue = risingColumn.Read(screen);
            if (!timedDodge.Active)
            {
                if (slam is not null) teachingOpening = (frame, frame.CapturedAt, slam, 1);
                else if (risingCue.FirstJumpAt != 0)
                    teachingOpening = (frame, risingCue.FirstJumpAt, HayabusaTeachingDodge.Shuriken3, risingCue.TimeScale);
                else if (wall is { } anchor) teachingOpening = (frame, anchor, HayabusaTeachingDodge.Shuriken4, 1);
            }
        }
        if (!boss && frame.CapturedAt - lastBossFrame >= Qpc.Milliseconds(150)) groundSlam.Reset();
        if (screen.DodgeControls is { } controls) lastDodgeControls = controls;
        ownsBoss |= boss;
        if (screen.Scene is GameScene.TrainingSetup or GameScene.Home) ownsBoss = false;
        stage = Stage.Waiting;
        skill = default;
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
            damageLog.TryObserve(screen, upright, elapsed, relayed,
                timedDodge.Active && teachingPlan is { } plan ? (plan.Id, plan.Name) : null);
        bool moving = motion.Observe(upright, frame.CapturedAt);
        if (stage is Stage.Boss or Stage.Opening)
        {
            if (!moving) stage = Stage.Stalled;
            else if (!observeOnly && survivalStart == 0 && stage == Stage.Boss && screen.Advice is { Point: null } advice &&
                frame.CapturedAt - lastSkill >= Qpc.Milliseconds(125))
            {
                var ninjutsu = opening.ReadNinjutsu(upright, onRope: true, allowWhiteCharge: true);
                skill = HayabusaTrialView.SelectNinjutsu(upright, ninjutsu, runeButton,
                    advice.AllowsSkill && frame.CapturedAt - lastPrimary >= Qpc.Milliseconds(500));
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
        bool timedOut = survivalStart != 0 ? frame.CapturedAt - survivalStart >= Qpc.Milliseconds(1_080_000)
            : elapsed >= Qpc.Milliseconds(600_000);
        if (stage != Stage.Boss || timedOut) learning?.Clear();
        if (timedOut || stage is Stage.Victory or Stage.Defeat)
        {
            if (!observeOnly) touch.ChangeScene(frame);
            if (completion.TrySetResult())
                status(stage switch { Stage.Victory => "隼白训练已确认胜利结算。", Stage.Defeat => "隼白训练已确认失败结算。",
                    _ when survivalStart != 0 => "隼白生存训练已到达十八分钟保护时限。", _ => "隼白训练已到达十分钟时限。" });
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
                kernel.Stop(frame, touch);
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
        if (stage == Stage.Boss)
        {
            if (learning is not null)
            {
                learning.Observe(screen, upright, touch, motion.ChangedAt);
                if (reader.HayabusaEmergencyWeapon is { } emergency)
                    PressAdvice(new(HayabusaMove.Weapon, emergency));
                return;
            }
            bool timed = TryTimedDodge(frame, touch);
            var preparation = timed ? null : risingCue.Preparation(screen);
            if (preparation == HayabusaMove.FlipUp && screen.DodgeControls is { } up &&
                frame.CapturedAt - lastRisingPreparation > Qpc.Milliseconds(400))
            {
                PressAdvice(up.DodgeMove(HayabusaMove.FlipUp));
                lastRisingPreparation = frame.CapturedAt;
            }
            else if (!timed && preparation is null && screen.Advice is { Point: { } } advice)
                PressAdvice(advice);
            if (reader.HayabusaEmergencyWeapon is { } ready)
                PressAdvice(new(HayabusaMove.Weapon, ready));
            if (timed || preparation.HasValue || screen.Advice?.Point is not null) return;
        }
        if (stage == Stage.Opening) kernel.DriveGround(frame, touch, true);
        if (stage == Stage.Boss && screen.Advice is { Point: null } idle)
        {
            kernel.Ninjutsu.ObserveCharacter(upright, frame.CapturedAt);
            var ready = skill.Primary ? skill.Point : null;
            var followUp = skill.Primary ? null : skill.Point;
            // Keep hazard clearance in the scene policy, while the core owns charging
            // and character continuations. A visible native rune still takes priority.
            if (idle.AllowsSkill || followUp.HasValue)
                kernel.UpdateNinjutsu(screen, touch, ready, followUp, upright, submitted: pressed =>
                {
                    receipts.Enqueue(("Ninjutsu", pressed, null, null));
                    lastSkill = frame.CapturedAt;
                    if (ready.HasValue) lastPrimary = lastSkill;
                });
        }

        void PressAdvice(HayabusaAdvice action)
        {
            int finger = action.Move == HayabusaMove.Weapon ? 4 : 5;
            if (action.Point is { } target && TapAction(action.Move.ToString(), target, touch, finger, holdMs: 25) is { } pressed)
                reader.AcceptHayabusaAdvice(screen, action, pressed);
        }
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
            if (opening.Plan == HayabusaTeachingDodge.Shuriken3 &&
                (!HayabusaRisingCue.Ready(screen) || now - opening.Anchor > Qpc.Milliseconds(35)))
                return false;
            teachingOpening = null;
            timedStart = frame;
            teachingPlan = opening.Plan;
            var steps = opening.TimeScale == 1 ? teachingPlan.Steps : teachingPlan.Steps.Select(step =>
                step with { OffsetMs = (int)Math.Round(step.OffsetMs * opening.TimeScale) }).ToArray();
            long anchor = Math.Max(opening.Anchor, now - Qpc.Milliseconds(steps[0].OffsetMs));
            timedDodge.Start(frame, frame.Sequence, anchor, steps);
            if (timing is not null)
                timingOpenings.Enqueue(new { kind = "opening", board = teachingPlan.Id, epoch = frame.Sequence,
                    frequency = Stopwatch.Frequency, cueQpc = opening.Anchor, confirmedQpc = opening.Frame.CapturedAt,
                    decidedQpc = now, anchorQpc = anchor, timeScale = opening.TimeScale });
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
                    receipts.Enqueue((action, pressed.Task, sample, null));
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
        var timing = damageLog is not null ? new TouchDownTiming() : null;
        if (!screen.TapAt(point, touch, finger, holdMs, pressed, timing)) return null;
        receipts.Enqueue((action, pressed.Task, null, timing is null ? null : new(screen.Frame, point, timing,
            action == nameof(HayabusaMove.Weapon) && reader.IsHayabusaWeaponRetry(point))));
        if (timing is not null && finger == HayabusaTimedTap.Finger) damageLog?.TrackPress(action, screen.Frame, pressed.Task, timing);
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
                if (next.Immediate is { } input)
                    timing?.Invoke(new { kind = "immediate", move = next.Action, weaponRetry = input.WeaponRetry, frame = input.Frame.Sequence,
                        capturedQpc = input.Frame.CapturedAt, startedQpc = delivered ? Volatile.Read(ref input.Down.Started) : (long?)null,
                        frequency = Stopwatch.Frequency, point = input.Point, delivered });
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
        kernel.Dispose();
        view.Dispose();
        runeButton.Dispose();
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
                         "hayabusa-shadow-result-name", "hayabusa-training-relay-free",
                         "hayabusa-training-win-stamp", "hayabusa-training-win-title" })
            {
                using var original = Cv2.ImRead(Path.Combine(assets, name + ".png"), ImreadModes.Grayscale);
                if (original.Empty()) throw new InvalidDataException($"缺少训练识别模板 {name}。");
                double[] scales = name switch
                {
                    "hayabusa-training-relay-free" or "hayabusa-training-win-stamp" or "hayabusa-training-win-title" => [1],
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
        // The name fades in over the result bar. Its lettering survives the brightness change.
        if (Matches("hayabusa-defeat", new(350, 10, 600, 200), .90, 25) &&
            Matches("hayabusa-shadow-result-name", new(240, 240, 420, 160), .90)) return false;
        if (Matches("hayabusa-training-win-stamp", new(480, 295, 320, 140), .93) &&
            Matches("hayabusa-training-win-title", new(453, 85, 360, 100), .93)) return true;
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

    internal static (ScreenPoint? Point, bool Primary) SelectNinjutsu(Mat rgba,
        (ScreenPoint? Ready, ScreenPoint? FollowUp) buttons, HayabusaRelayNinjutsu? runes, bool allowPrimary)
    {
        if (buttons.FollowUp is { } feather) return (feather, false);
        if (runes is not null)
        {
            var rune = runes.FollowUp(rgba, out bool active);
            if (active) return (rune, false);
        }
        if (!allowPrimary) return default;
        var primary = buttons.Ready ?? ChargedNinjutsu(rgba);
        return (primary, primary.HasValue);
    }

    public static ScreenPoint? ChargedNinjutsu(Mat rgba)
    {
        ScreenPoint rope = new(74, 374), upper = new(55, 62);
        if (BattleNinjutsuReader.HasCharge(rgba, rope, 58, allowWhiteCharge: true)) return rope;
        return BattleNinjutsuReader.HasCharge(rgba, upper, 48, allowWhiteCharge: true) ? upper : null;
    }

    internal static (ScreenPoint? Ready, ScreenPoint? FollowUp) PolicyNinjutsu(Mat rgba, BattleNinjutsuReader reader,
        HayabusaRelayNinjutsu runes)
    {
        var buttons = reader.ReadButtons(rgba, onRope: true, allowWhiteCharge: true);
        if (buttons.FollowUp is not null) return (null, buttons.FollowUp);
        var rune = runes.FollowUp(rgba, out bool active);
        if (active) return (null, rune);
        // Both observed first casts start below the portrait. The small top gauge
        // can remain full after a delivered tap. A cast moves/enlarges the white follow-up ring.
        ScreenPoint upperGauge = new(74, 335), lowerGauge = new(74, 374);
        if (BattleNinjutsuReader.HasBoundedCharge(rgba, upperGauge, 54, allowWhiteCharge: false)) return (upperGauge, null);
        return (BattleNinjutsuReader.HasBoundedCharge(rgba, lowerGauge, 58, allowWhiteCharge: true) ? lowerGauge : null, null);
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
