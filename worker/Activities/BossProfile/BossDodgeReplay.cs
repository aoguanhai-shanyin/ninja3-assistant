using System.Collections.Concurrent;
using OpenCvSharp;

namespace Ninja3Worker;

// This verification never opens a MuMu capture or a native input connection.
internal sealed class BossDodgeReplay(BossDodgeStrategy strategy)
{
    public async Task<object> Verify(string? profilePath, string strategyVersion)
    {
        var profile = Sample();
        var labels = BossOnsetModel.ParseNames("{7: 'corrected_start', 2: 'other'}");
        Check(labels[7] == "corrected_start" && labels[2] == "other", "ONNX class IDs were inferred from list order");
        VerifyProfileValidation();
        VerifyFlashThreats();
        VerifyFlashRayGeometry();
        await RejectLateFrames(profile);
        await FrozenFlashRay(profile);
        await DynamicFlash(profile);
        await CompleteAndRearm(profile);
        await CancelPending(profile, pause: false);
        await CancelPending(profile, pause: true);
        await ObserveOnly(profile);
        await DebugHitCorrelation(profile);
        VerifyBoundedDebug(profile);
        object? checkedProfile = null;
        if (profilePath is not null)
        {
            BossDodgeProfile loaded = BossDodgeProfile.Load(profilePath);
            using var model = await BossOnsetModel.Open(loaded, offlineCpu: true);
            using var image = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(0));
            var boxes = model.Read(new(1, 1, Qpc.Now), image);
            checkedProfile = new { bossId = loaded.BossId, loaded.Name, moves = loaded.Moves.Length,
                backend = model.Backend, modelPath = loaded.Model.Path, blankFrameDetections = boxes.Count,
                recognitionQualityVerified = false };
        }
        return new { passed = true, strategyVersion, mock = new { correctedOffsetMs = 140, correctedHoldMs = 90,
            pressesPerCue = 2, repeatedCueSuppressed = true, absentCueRearmed = true,
            stageChangeRevoked = true, pauseReleasedAndInvalidated = true, staleFramesRejected = true,
            lateCueNotRebased = true, observeOnlyNoInput = true, namesUseActualIds = true,
            actualPressTiming = true, cancelledReceiptsRetained = true, debugQueueBounded = true,
            debugHitCorrelatedToActualPress = true, flashUsesExecutionPose = true,
            flashThreatChecked = true, flashGroundChoosesJumpOrFlip = true,
            safeFlashWaits = true, uncertainFlashNoInput = true, onsetRayWithoutTracks = true,
            onsetRayCameraAndScale = true, onsetRayRoundOneSnapshots = true, onsetRayFrozenUntilExecution = true }, profile = checkedProfile };
    }

    private static BossDodgeProfile Sample() => new("hayabusa", "纠正时序验证",
        new("unused.onnx", 320, .5f, new string('0', 64)),
        [new("corrected", "已纠正招式", "corrected_start", "above",
            [new(140, HayabusaMove.Jump, 90), new(410, HayabusaMove.Drop, 45)])]);

    private static void VerifyProfileValidation()
    {
        const string json = """
            {"schema":"boss-dodge-profile-v1","boss_id":"hayabusa","name":"校验",
             "model":{"path":"unused.onnx","imgsz":320,"confidence":0.5,
               "sha256":"0000000000000000000000000000000000000000000000000000000000000000"},
             "moves":[{"id":"corrected","name":"招式","onset_class":"corrected_start","start_side":"above",
                "steps":[{"offset_ms":140,"action":"Jump","hold_ms":90},
                         {"offset_ms":410,"action":"Drop","hold_ms":45}]}]}
            """;
        var loaded = BossDodgeProfile.Parse(json, Environment.CurrentDirectory);
        Check(loaded.Moves[0].Steps[0].OffsetMs == 140 && loaded.Moves[0].Steps[0].HoldMs == 90,
            "loader changed corrected timing");
        Check(BossDodgeProfile.Parse(json.Replace("\"Jump\"", "\"DodgeFlash\""), Environment.CurrentDirectory)
            .Moves[0].Steps[0].Action == HayabusaMove.DodgeFlash, "DodgeFlash was not preserved by the loader");
        const string geometry = "\"flash_geometry\":{\"offset_y\":30,\"half_height\":67.5,\"reference_height\":1080},";
        string rayJson = json.Replace("\"steps\":[", geometry + "\"steps\":[");
        Check(BossDodgeProfile.Parse(rayJson, Environment.CurrentDirectory).Moves[0].FlashGeometry == new BossFlashGeometry(30, 67.5, 1080),
            "loader lost the source-height geometry parameters");
        foreach (string invalid in new[] { json.Replace("\"Jump\"", "\"Weapon\""),
            json.Replace("unused.onnx", "//server/models/onset.onnx"),
            json.Replace("corrected_start", "shuriken"),
            json.Replace("\"hold_ms\":90", "\"hold_ms\":501"),
            json.Replace("\"offset_ms\":410", "\"offset_ms\":180") })
        {
            bool rejected = false;
            try { BossDodgeProfile.Parse(invalid, Environment.CurrentDirectory); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "unsupported actions, holds, or overlapping steps were silently accepted");
        }
        foreach (string invalid in new[] { rayJson.Replace("\"reference_height\":1080", "\"reference_height\":true"),
            rayJson.Replace("\"reference_height\":1080", "\"reference_height\":0"),
            rayJson.Replace("\"offset_y\":30", "\"offset_y\":1081"),
            rayJson.Replace("\"offset_y\":30", "\"offset_y\":1e309"),
            rayJson.Replace("\"half_height\":67.5", "\"half_height\":0"),
            rayJson.Replace("\"half_height\":67.5", "\"half_height\":1081"),
            rayJson.Replace("\"half_height\":67.5", "\"half_height\":true"),
            rayJson.Replace("\"half_height\":67.5", "\"extra\":1,\"half_height\":67.5"),
            rayJson.Replace("\"offset_y\":30,", "") })
        {
            bool rejected = false;
            try { BossDodgeProfile.Parse(invalid, Environment.CurrentDirectory); }
            catch (InvalidDataException) { rejected = true; }
            Check(rejected, "invalid or ambiguous flash geometry was silently accepted");
        }
    }

    private static BossOnsetDetection FlashOnset(double centerY, float confidence = .9f) =>
        new("corrected", confidence, new(1000, (float)centerY - 60, 1120, (float)centerY + 60, confidence));

    private static BossDodgeObservation RayPose(RopePosition player, double vy = 0) => new(true,
        player.Below ? "below" : "above", null, true, Position: player, Controls: new(player.Below),
        RopeHeight: player.Rope, PlayerVerticalVelocity: vy);

    private void VerifyFlashRayGeometry()
    {
        var geometry = new BossFlashGeometry(20, 45, 720);
        var ground = new RopePosition(420, 393, 425, false, true);
        var below = ground with { Y = 460, Grounded = false };
        var air = ground with { Y = 330, Airborne = true, Grounded = false };
        foreach (var (position, vy, rayY, expected) in new[]
        {
            (ground, 0d, 410d, HayabusaMove.Jump),
            (ground, 0d, 370d, HayabusaMove.FlipDown),
            (ground, 0d, 393d, HayabusaMove.Jump), // Initial overlap must not reject the completed jump pose.
            (below, 0d, 465d, HayabusaMove.FlipUp),
            (below, 0d, 340d, HayabusaMove.Wait),
            (air, -300d, 300d, HayabusaMove.Drop)
        })
        {
            var result = strategy.ResolveFlashRay(RayPose(position, vy), geometry, FlashOnset(rayY - 20), 425, .5f);
            Check(result.Move == expected && result.Endpoints?.All(row => double.IsFinite(row.Separation)) == true,
                $"onset ray at {rayY} expected {expected}, got {result}");
        }
        var current = RayPose(new(420, 369, 401, false, true));
        var calibrated = strategy.ResolveFlashRay(current, geometry, FlashOnset(365.88), 387, .5f);
        var scaled = strategy.ResolveFlashRay(current, new(30, 67.5, 1080), FlashOnset(365.88), 387, .5f);
        Check(Math.Abs(calibrated.RayY!.Value - 399.88) < .0001 && scaled.RayY == calibrated.RayY &&
            scaled.RayHalfHeight == 45 && scaled.Move == calibrated.Move, "904 snapshot camera compensation or 1080-to-720 scaling changed the ray");
        var shifted = current with { Position = current.Position!.Value with { Y = 409, Rope = 441 }, RopeHeight = 441 };
        var compensated = strategy.ResolveFlashRay(shifted, geometry, FlashOnset(365.88), 387, .5f);
        Check(compensated.Move == calibrated.Move && Math.Abs(compensated.RayY!.Value - calibrated.RayY.Value - 40) < .0001,
            "camera movement changed the relative flash decision");
        Check(strategy.ResolveFlashRay(RayPose(ground), new(20, 200, 720), FlashOnset(373), 425, .5f).Move is null,
            "a ray covering every completed pose still generated input");
        Check(strategy.ResolveFlashRay(RayPose(ground), geometry, FlashOnset(373, .1f), 425, .5f).Reason == "onset-geometry-unconfirmed" &&
            strategy.ResolveFlashRay(RayPose(ground), geometry, FlashOnset(373), null, .5f).Reason == "onset-geometry-unconfirmed",
            "missing frozen rope or low-confidence onset became a trusted ray");
        // Round 1 cue ropes were not logged; these fixed 443/444 values are screenshot estimates, not measured SDK state.
        foreach (var (top, bottom, confidence, x, y, rope) in new[]
        {
            (275.62415f, 485.07886f, .55816895f, 368.291, 394.539, 443),
            (305.98483f, 485.93832f, .4592233f, 378d, 396d, 444)
        })
        {
            var pose = RayPose(new(x, y, rope, false, true));
            var onset = new BossOnsetDetection("corrected", confidence, new(1000, top, 1200, bottom, confidence));
            Check(strategy.ResolveFlash(pose).Reason == "threat-unconfirmed" &&
                strategy.ResolveFlashRay(pose, geometry, onset, rope, .25f).Move == HayabusaMove.Jump,
                "round 1 ray still depended on the absent old flash track");
            Check(strategy.ResolveFlashRay(pose with { Position = null }, geometry, onset, rope, .25f)
                .Reason == "player-state-unconfirmed", "cue 4619 unknown player state generated a ray dodge");
        }
    }

    private async Task FrozenFlashRay(BossDodgeProfile profile)
    {
        var move = profile.Moves[0] with { StartSide = "either", Steps = [new(140, HayabusaMove.DodgeFlash, 25)],
            FlashGeometry = new(20, 45, 720) };
        var rayProfile = profile with { Moves = [move] };
        var frozen = FlashOnset(445);
        var cue = RayPose(new(420, 393, 425, false, true)) with { Move = move, Detection = frozen };
        var execution = RayPose(new(420, 495, 455, false, false)) with { Move = move, Detection = FlashOnset(200) };
        var device = new RecordedTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        FrameStamp Frame() => Stamp(touch, ref sequence);
        var timeline = strategy.CreateTimeline(rayProfile, false, _ => { }, debug: true);
        var anchor = Frame();
        timeline.Observe(anchor, cue, touch, Qpc.Now);
        await Pump(85, () => timeline.Observe(Frame(), cue, touch, Qpc.Now));
        Check(device.Events.IsEmpty, "onset ray queued input before its target");
        await Pump(250, () => timeline.Observe(Frame(), execution, touch, Qpc.Now));
        Check(timeline.Delivered == 1 && !timeline.Active && device.Events.Count == 2 &&
            device.Events.First().Point == new ScreenPoint(1090, 630) && !device.Events.Last().Down,
            "track-free onset ray failed to execute or release FlipUp from the current pose");
        var debug = new List<BossDodgeDebugEvent>();
        timeline.ReportDebug(debug.Add);
        var resolved = debug.Single(row => row.Kind == "resolve");
        Check(resolved is { Action: "FlipUp", GeometrySource: "onset-ray", PredictionMethod: "endpoint-heuristic",
            PlanningHorizonMs: 240, CueRopeY: 425, CurrentRopeY: 455, RayY: 495, RayHalfHeight: 45 } &&
            resolved.Body == frozen.Body && resolved.AnchorQpc == anchor.CapturedAt,
            "later detection drift or camera motion replaced the frozen onset geometry");
        var pressed = debug.Single(row => row.Kind == "pressed");
        Check(pressed.GeometrySource == "onset-ray" && pressed.Delivered == true &&
            pressed.StartedQpc >= anchor.CapturedAt + Qpc.Milliseconds(140) &&
            pressed.StartedQpc <= anchor.CapturedAt + Qpc.Milliseconds(175), "onset ray changed the deadline or actual press telemetry");
    }

    private static HayabusaTrack Flash(double y, int hits = 2) => new(1,
        new("flash", new(610, (float)y - 8, 690, (float)y + 8, .9f)), 650, y, -800, 0, hits);

    private void VerifyFlashThreats()
    {
        var grounded = new RopePosition(420, 393, 425, false, true);
        var below = grounded with { Y = 460, Grounded = false };
        var air = grounded with { Y = 330, Airborne = true, Grounded = false };
        foreach (var (position, vy, attackY, action) in new[]
        {
            (grounded, 0d, 410d, HayabusaMove.Jump),
            (grounded, 0d, 370d, HayabusaMove.FlipDown),
            (below, 0d, 460d, HayabusaMove.FlipUp),
            (air, -300d, 300d, HayabusaMove.Drop),
            (below, 0d, 393d, HayabusaMove.Wait)
        })
        {
            var response = HayabusaGuidance.AssessFlash(position, 0, vy, [Flash(attackY)]);
            Check(response?.Move == action, $"flash collision assessment at {position.Y} expected {action}, got {response}");
            var observed = new BossDodgeObservation(true, position.Below ? "below" : "above", null, true,
                Position: position, Controls: new(position.Below), FlashResponse: response);
            Check(strategy.ResolveFlash(observed).Move == action, "flash resolver changed the assessed action");
        }
        foreach (var (attackY, wanted, other) in new[]
        {
            (410d, HayabusaMove.Jump, HayabusaMove.FlipDown),
            (370d, HayabusaMove.FlipDown, HayabusaMove.Jump)
        })
        {
            var selected = HayabusaGuidance.EstimateMotion(grounded, 0, 0, [Flash(attackY)], wanted, .32);
            var alternative = HayabusaGuidance.EstimateMotion(grounded, 0, 0, [Flash(attackY)], other, .32);
            Check(selected.Clearance > alternative.Clearance && selected.Clearance >= 1.2,
                $"flash at {attackY} did not make {wanted} safer than {other}");
        }
        Check(HayabusaGuidance.AssessFlash(grounded, 0, 0, []) is null &&
            HayabusaGuidance.AssessFlash(grounded, 0, 0, [Flash(393, hits: 1)]) is null,
            "an absent or unconfirmed attack became a trusted flash threat");
        var wide = Flash(410) with { X = 640, Vx = 0,
            Object = new("flash", new(0, 320, 1280, 500, .9f)) };
        Check(HayabusaGuidance.AssessFlash(grounded, 0, 0, [wide]) is { Move: null, Reason: "unsafe-response" },
            "a blocked destination still generated a flash dodge");
    }

    private async Task DynamicFlash(BossDodgeProfile profile)
    {
        var move = profile.Moves[0] with { StartSide = "either", Steps = [new(140, HayabusaMove.DodgeFlash, 25)] };
        var dynamicProfile = profile with { Moves = [move] };
        var grounded = new RopePosition(420, 393, 425, false, true);
        var below = grounded with { Y = 460, Grounded = false };
        BossDodgeObservation Cue(RopePosition position, double attackY) => new(true,
            position.Below ? "below" : "above", move, true, Position: position, Controls: new(position.Below),
            FlashResponse: HayabusaGuidance.AssessFlash(position, 0, 0, [Flash(attackY)]));
        var device = new RecordedTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        FrameStamp Frame() => Stamp(touch, ref sequence);
        var timeline = strategy.CreateTimeline(dynamicProfile, false, _ => { }, debug: true);
        var anchor = Frame();
        timeline.Observe(anchor, Cue(grounded, 370), touch, Qpc.Now);
        await Pump(85, () => timeline.Observe(Frame(), Cue(grounded, 370), touch, Qpc.Now));
        Check(device.Events.IsEmpty, "dynamic flash was resolved and queued before its target time");
        await Pump(240, () => timeline.Observe(Frame(), Cue(below, 460), touch, Qpc.Now));
        var events = device.Events.ToArray();
        Check(events.Length == 2 && events[0].Down && !events[1].Down &&
            events[0].Point == new ScreenPoint(1090, 630) && timeline.Delivered == 1 && !timeline.Active,
            "dynamic flash used the onset pose or failed to release its actual contact");
        Check(events[0].At >= anchor.CapturedAt + Qpc.Milliseconds(140) &&
            events[0].At <= anchor.CapturedAt + Qpc.Milliseconds(175), "dynamic flash rebased the original cue deadline");
        var debug = new List<BossDodgeDebugEvent>();
        timeline.ReportDebug(debug.Add);
        Check(debug.Single(row => row.Kind == "resolve") is { Action: "FlipUp", RequestedAction: "DodgeFlash" } resolved &&
            resolved.Position == below && resolved.AnchorQpc == anchor.CapturedAt &&
            debug.Any(row => row.Kind == "pressed" && row.Action == "FlipUp" && row.Delivered == true),
            "dynamic flash lost its resolution pose or actual press telemetry");

        foreach (string scenario in new[] { "already-safe", "threat-unconfirmed", "player-state-unconfirmed", "controls-mismatch", "paused" })
        {
            await touch.Pause();
            Check(touch.Resume(), "dynamic flash fixture did not resume");
            int before = device.Events.Count;
            var trial = strategy.CreateTimeline(dynamicProfile, false, _ => { }, debug: true);
            var cue = scenario == "already-safe" ? Cue(below, 393) : Cue(grounded, 393);
            if (scenario == "threat-unconfirmed") cue = cue with { FlashResponse = null };
            if (scenario == "player-state-unconfirmed") cue = cue with { Position = grounded with { Grounded = false } };
            if (scenario == "controls-mismatch") cue = cue with { Controls = new(true) };
            // No press is expected here. Supply the exact decision frame so a
            // scheduler stall cannot turn an uncertain pose into a missed deadline.
            var start = Frame();
            trial.Observe(start, cue, touch, start.CapturedAt);
            void At(int offset)
            {
                long at = start.CapturedAt + Qpc.Milliseconds(offset);
                trial.Observe(Frame() with { CapturedAt = at }, cue, touch, at);
            }
            At(85);
            if (scenario == "paused")
            {
                await touch.Pause();
                Check(touch.Resume(), "dynamic flash pause barrier did not finish");
            }
            At(move.Steps[0].OffsetMs);
            At(260);
            Check(device.Events.Count == before && !trial.Active && trial.Delivered == 0,
                $"dynamic flash sent input for {scenario}");
            debug.Clear();
            trial.ReportDebug(debug.Add);
            Check(!debug.Any(row => row.Kind == "submit"), $"dynamic flash submitted a touch for {scenario}");
            Check(debug.Any(row => scenario == "paused" ? row.Kind == "cancel" :
                row.Kind == "resolve" && row.Reason == (scenario == "controls-mismatch" ? "player-state-unconfirmed" : scenario)),
                $"dynamic flash did not record why {scenario} sent no input");
        }
        await ObserveOnly(dynamicProfile);
    }

    private async Task CompleteAndRearm(BossDodgeProfile profile)
    {
        var device = new RecordedTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var timeline = strategy.CreateTimeline(profile, false, _ => { }, debug: true);
        long sequence = 0;
        FrameStamp Frame() => Stamp(touch, ref sequence);
        var first = Frame();
        var cue = new BossDodgeObservation(true, "above", profile.Moves[0], true);
        timeline.Observe(first, cue, touch, Qpc.Now);
        await Pump(850, () => timeline.Observe(Frame(), cue, touch, Qpc.Now));
        Check(timeline.Triggered == 1 && timeline.Delivered == 2 && !timeline.Active,
            "one persistent cue did not produce exactly one completed plan");
        var events = device.Events.ToArray();
        Check(events.Length == 4 && events.Select(e => e.Down).SequenceEqual([true, false, true, false]),
            "corrected plan did not release both contacts");
        Check(events[0].Point == new ScreenPoint(1090, 630) && events[2].Point == new ScreenPoint(190, 630),
            "corrected movement order changed");
        Check(events[0].At >= first.CapturedAt + Qpc.Milliseconds(140) &&
            events[0].At <= first.CapturedAt + Qpc.Milliseconds(175) &&
            events[2].At >= first.CapturedAt + Qpc.Milliseconds(410) &&
            events[2].At <= first.CapturedAt + Qpc.Milliseconds(445), "offsets were not anchored to the detection frame");
        Check(events[1].At - events[0].At >= Qpc.Milliseconds(85) &&
            events[1].At - events[0].At <= Qpc.Milliseconds(125) &&
            events[3].At - events[2].At >= Qpc.Milliseconds(40) &&
            events[3].At - events[2].At <= Qpc.Milliseconds(80), "configured hold times were lost");
        var absent = new BossDodgeObservation(true, "above", null, false);
        await Pump(560, () => timeline.Observe(Frame(), absent, touch, Qpc.Now));
        timeline.Observe(Frame(), cue, touch, Qpc.Now);
        await Pump(550, () => timeline.Observe(Frame(), cue, touch, Qpc.Now));
        Check(timeline.Triggered == 2 && timeline.Delivered == 4 && device.Events.Count == 8,
            "a new cue after the clear interval was not rearmed");
        await touch.Pause();
        var debug = new List<BossDodgeDebugEvent>();
        timeline.ReportDebug(debug.Add);
        Check(debug.Count(row => row.Kind == "cue") == 2 && debug.Count(row => row.Kind == "completed") == 2,
            "debug did not retain cue and plan completion events");
        var submitted = debug.Where(row => row.Kind == "submit").ToArray();
        var pressed = debug.Where(row => row.Kind == "pressed").ToArray();
        var actual = device.Events.Where(row => row.Down).ToArray();
        Check(submitted.Length == 4 && pressed.Length == 4, "step submission or SDK receipt telemetry was lost");
        for (int i = 0; i < pressed.Length; i++)
        {
            var value = pressed[i];
            int offset = profile.Moves[0].Steps[value.Step!.Value - 1].OffsetMs;
            Check(value.Delivered == true && value.StartedQpc == actual[i].At &&
                value.TargetQpc == value.AnchorQpc + Qpc.Milliseconds(offset) &&
                value.StartedQpc >= value.DueQpc && value.StartedQpc <= value.DeadlineQpc &&
                value.CueGeneration > 0 && value.CueFrame > 0,
                "debug used submission time instead of the actual SDK press or rebased the anchor");
        }
    }

    private async Task CancelPending(BossDodgeProfile profile, bool pause)
    {
        var device = new RecordedTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var timeline = strategy.CreateTimeline(profile, false, _ => { }, debug: true);
        long sequence = 0;
        FrameStamp Frame() => Stamp(touch, ref sequence);
        var cue = new BossDodgeObservation(true, "above", profile.Moves[0], true);
        timeline.Observe(Frame(), cue, touch, Qpc.Now);
        await Pump(85, () => timeline.Observe(Frame(), cue, touch, Qpc.Now));
        if (pause)
        {
            await touch.Pause();
            Check(touch.Resume(), "pause release barrier did not complete");
            timeline.Observe(Frame(), cue, touch, Qpc.Now);
        }
        else
            timeline.Observe(Frame(), new(false, null, null, false), touch, Qpc.Now);
        await Pump(450, () => timeline.Observe(Frame(), cue, touch, Qpc.Now));
        Check(device.Events.IsEmpty && !timeline.Active && timeline.Triggered == 1,
            pause ? "resuming revived a previous-generation plan" : "a scene change did not revoke pending input");
        var debug = new List<BossDodgeDebugEvent>();
        timeline.ReportDebug(debug.Add);
        Check(debug.Any(row => row.Kind == "cancel") &&
            debug.Any(row => row.Kind == "pressed" && row.Delivered == false && row.StartedQpc is null),
            "cancelling a pending step discarded its failed SDK receipt evidence");

        if (pause)
        {
            var heldProfile = profile with { Moves = [profile.Moves[0] with { Steps = [new(60, HayabusaMove.Jump, 300)] }] };
            var held = strategy.CreateTimeline(heldProfile, false, _ => { });
            held.Observe(Frame(), cue with { Move = heldProfile.Moves[0] }, touch, Qpc.Now);
            await Pump(105, () => held.Observe(Frame(), cue with { Move = heldProfile.Moves[0] }, touch, Qpc.Now));
            Check(device.Events.Count == 1, "held-contact pause fixture never pressed");
            await touch.Pause();
            Check(device.Events.Count == 2 && !device.Events.Last().Down, "pause left a contact held");
        }
    }

    private async Task RejectLateFrames(BossDodgeProfile profile)
    {
        var device = new RecordedTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        var cue = new BossDodgeObservation(true, "above", profile.Moves[0], true);
        var stale = strategy.CreateTimeline(profile, false, _ => { });
        var frame = Stamp(touch, ref sequence);
        stale.Observe(frame with { CapturedAt = frame.CapturedAt - Qpc.Milliseconds(250) }, cue, touch, Qpc.Now);
        Check(stale.Triggered == 0 && !stale.Active, "a stale frame triggered input");
        var immediate = profile with { Moves = [profile.Moves[0] with { Steps = [new(0, HayabusaMove.Jump, 25)] }] };
        var late = strategy.CreateTimeline(immediate, false, _ => { });
        frame = Stamp(touch, ref sequence);
        late.Observe(frame with { CapturedAt = frame.CapturedAt - Qpc.Milliseconds(100) },
            cue with { Move = immediate.Moves[0] }, touch, Qpc.Now);
        await Task.Delay(80);
        Check(!late.Active && device.Events.IsEmpty, "late recognition rebased the cue to send catch-up input");
    }

    private async Task ObserveOnly(BossDodgeProfile profile)
    {
        var device = new RecordedTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var timeline = strategy.CreateTimeline(profile, true, _ => { }, debug: true);
        long sequence = 0;
        var cue = new BossDodgeObservation(true, "above", profile.Moves[0], true);
        await Pump(500, () => timeline.Observe(Stamp(touch, ref sequence), cue, touch, Qpc.Now));
        Check(timeline.Triggered == 1 && device.Events.IsEmpty, "observe-only emitted input");
        var debug = new List<BossDodgeDebugEvent>();
        timeline.ReportDebug(debug.Add);
        Check(debug.Count == 1 && debug[0] is { Kind: "cue", Reason: "observe-only", StartedQpc: null },
            "observe-only telemetry invented a submitted or actual SDK press");
    }

    private async Task DebugHitCorrelation(BossDodgeProfile profile)
    {
        var device = new RecordedTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var log = new HayabusaDamageLog();
        var single = profile with { Moves = [profile.Moves[0] with { Steps = [new(60, HayabusaMove.Jump, 25)] }] };
        var timeline = strategy.CreateTimeline(single, false, _ => { }, debug: true, damageLog: log);
        long sequence = 0;
        var cue = new BossDodgeObservation(true, "above", single.Moves[0], true);
        await Pump(150, () => timeline.Observe(Stamp(touch, ref sequence), cue, touch, Qpc.Now));
        Check(device.Events.Any(row => row.Down), "debug hit fixture never pressed");
        using var image = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(0));
        var red = new Scalar(210, 10, 10, 255);
        Cv2.Line(image, new Point(631, 380), new Point(655, 380), red);
        Cv2.Line(image, new Point(631, 390), new Point(655, 390), red);
        var frame = Stamp(touch, ref sequence);
        var screen = new GameScreen(frame, GameScene.Battle, Player: new(603, 410, 683, 490, .8f));
        Check(log.TryObserve(screen, image, Qpc.Milliseconds(150), false, null),
            "debug hit sample was not accepted");
        log.Dispose();
        var hits = new List<HayabusaHitEvent>();
        log.Report(hits.Add);
        Check(hits.Count == 1 && hits[0].LastDodge == nameof(HayabusaMove.Jump) &&
            hits[0].SinceDodgeMs is >= 0 and < 300 && hits[0].CapturedAt == frame.CapturedAt,
            "profile hit telemetry did not correlate with the actual scheduled SDK press");
        await touch.Pause();
    }

    private void VerifyBoundedDebug(BossDodgeProfile profile)
    {
        var plain = strategy.CreateTimeline(profile, true, _ => { });
        Check(ProtocolJson.ToElement(plain.Metrics()).GetProperty("debug").ValueKind == System.Text.Json.JsonValueKind.Null,
            "debug-disabled timeline allocated telemetry");
        using var touch = new TouchLoop(new RecordedTouch());
        touch.Initialized.GetAwaiter().GetResult();
        long sequence = 0;
        var initial = Stamp(touch, ref sequence);
        var timeline = strategy.CreateTimeline(profile, true, _ => { }, debug: true);
        var cue = new BossDodgeObservation(true, "above", profile.Moves[0], true);
        var absent = new BossDodgeObservation(true, "above", null, false);
        long at = initial.CapturedAt;
        for (int i = 0; i < 1000; i++)
        {
            Observe(cue, at);
            Observe(absent, at + Qpc.Milliseconds(1));
            Observe(absent, at + Qpc.Milliseconds(502));
            at += Qpc.Milliseconds(503);
        }
        var metrics = ProtocolJson.ToElement(timeline.Metrics()).GetProperty("debug");
        var events = new List<BossDodgeDebugEvent>();
        timeline.ReportDebug(events.Add);
        Check(events.Count == 128 && metrics.GetProperty("dropped").GetInt64() == 872,
            "unconsumed debug events were not bounded or counted as dropped");

        void Observe(BossDodgeObservation value, long captured) => timeline.Observe(
            new(++sequence, initial.Generation, captured), value, touch, captured);
    }

    private static FrameStamp Stamp(TouchLoop touch, ref long sequence) => touch.TryStamp(++sequence, out var frame)
        ? frame : throw new InvalidOperationException("Mock touch loop is paused.");

    private static async Task Pump(int milliseconds, Action action)
    {
        long until = Qpc.Now + Qpc.Milliseconds(milliseconds);
        while (Qpc.Now < until) { action(); await Task.Delay(4); }
    }

    private static void Check(bool condition, string reason)
    {
        if (!condition) throw new InvalidDataException("Boss profile replay: " + reason);
    }

    private sealed class RecordedTouch : ITouchDevice
    {
        public readonly ConcurrentQueue<(bool Down, ScreenPoint Point, long At)> Events = new();
        private ScreenPoint point;
        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            started = Qpc.Now;
            if (started > deadline) return false;
            point = new(x, y);
            Events.Enqueue((true, point, started));
            return true;
        }
        public void Up(int finger) => Events.Enqueue((false, point, Qpc.Now));
    }
}
