using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;
using static Ninja3Worker.VisionPerformanceReplay;

namespace Ninja3Worker;

internal sealed class CombatPerformanceReplay(string repository, string assets, int rounds) : IDisposable
{
    private const string Training = "2026-12-14/training185-combat/";
    private const string Brawl = "2026-12-05/weekend-brawl-";
    private readonly List<Mat> frames = [];
    private long sequence;

    public static async Task<object> Verify(string repository, string assets, int rounds, string suite, bool offlineCpu)
    {
        if (rounds is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(rounds));
        if (suite is not ("all" or "combat" or "weekend"))
            throw new ArgumentException("Expected --suite all, combat or weekend.");
        using var replay = new CombatPerformanceReplay(repository, assets, rounds);
        return new
        {
            verified = true, rounds,
            dispatch = suite != "weekend" ? await replay.Dispatch() : null,
            buttons = suite != "weekend" ? replay.Buttons() : null,
            race = suite != "combat" ? await replay.Race(offlineCpu) : null,
            brawl = suite != "combat" ? await replay.BrawlCombat(offlineCpu) : null
        };
    }

    private Mat Read(string file, bool allowCrop = false)
    {
        using var bgr = Cv2.ImRead(Path.Combine(repository, "tests/fixtures/evidence", file));
        if (bgr.Empty() || bgr.Width > FrameLoop.Width || bgr.Height > FrameLoop.Height ||
            (!allowCrop && bgr.Size() != new Size(FrameLoop.Width, FrameLoop.Height)))
            throw new InvalidDataException(file);
        // Some training captures contain only the top left part of the screen.
        var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
        frames.Add(rgba);
        using var region = new Mat(rgba, new Rect(0, 0, bgr.Width, bgr.Height));
        Cv2.CvtColor(bgr, region, ColorConversionCodes.BGR2RGBA);
        return rgba;
    }

    public void Dispose()
    {
        foreach (var frame in frames) frame.Dispose();
    }

    private sealed class TimedDevice : ITouchDevice
    {
        public readonly ConcurrentQueue<(ScreenPoint Point, long Tick)> Presses = new();

        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            started = Qpc.Now;
            if (started > deadline) return false;
            if (finger == 3) Presses.Enqueue((new(x, y), started));
            return true;
        }

        public void Up(int finger) { }
    }

    private async Task<object> Dispatch()
    {
        string chain = Path.Combine(assets, "ninjutsu-purple-chain.png");
        if (!File.Exists(chain)) throw new FileNotFoundException("Missing ninjutsu follow-up template.", chain);
        const string season = "2026-12-10/season-update/";
        (string File, ScreenPoint Point)[] cases =
        [
            (season + "185-silver-gold-ready", new(82, 338)), (season + "185-silver-white-no-runes", new(82, 338)),
            (season + "185-silver-lit-runes", new(82, 338)), (season + "third-ninjutsu-ready", new(85, 339)),
            (season + "third-ninjutsu-chain", new(82, 338)), (Training + "full-before-boss", new(74, 335)),
            (Training + "owl-185-follow-up", new(82, 338)), (Training + "ziyuan-lit-follow-up", new(84, 337)),
            (Training + "weili-ready-boss", new(82, 338)), ("2026-12-03/185-ninjutsu/blood-ready", new(82, 338))
        ];
        var images = cases.Select(c => Read(c.File + ".png", allowCrop: true)).ToArray();
        var device = new TimedDevice();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        using var combat = new WarmSnowCombat(assets);
        List<double> samples = [];
        for (int round = 0; round <= rounds; round++)
        for (int i = 0; i < cases.Length; i++)
        {
            if (!touch.TryStamp(++sequence, out var frame)) throw new InvalidOperationException();
            combat.Decide(new GameScreen(frame, GameScene.Battle), touch, images[i], new(true, default, default, default));
            await Task.Delay(40);
            combat.Stop(frame, touch);
            bool pressed = device.Presses.TryDequeue(out var hit);
            // The first JIT compilation can exceed the live touch deadline.
            if (round == 0 && !pressed) continue;
            if (!pressed || hit.Point != cases[i].Point || !device.Presses.IsEmpty)
                throw new InvalidDataException($"Round {round}, expected one press at {cases[i].Point} on {cases[i].File}, got {hit}.");
            if (round != 0) samples.Add(Stopwatch.GetElapsedTime(frame.CapturedAt, hit.Tick).TotalMilliseconds);
        }
        return Summary(samples);
    }

    private object Buttons()
    {
        const string snow = "2026-12-14/snow-multi/";
        (string File, int Mask)[] cases =
        [
            ("2026-11-27/family-abyss-152/boss-spent-cards", 66), ("2026-12-03/185-ninjutsu/blood-ready", 194),
            (snow + "right-weapon-cooling", 0), (snow + "right-weapon-first-ready", 128),
            (snow + "right-weapon-orange-followup", 64), (snow + "he-luo-dim-right-weapon", 193),
            (Training + "weapon-countdown", 0), (Training + "weapon-second-ready-video", 64)
        ];
        var images = cases.Select(c => Read(c.File + ".png", allowCrop: true)).ToArray();
        var weapon = new HayabusaWeapons(allowSecondStage: true);
        var main = new ScreenPoint(380, 628);
        int[] times = [0, 300, 700, 970, 1210, 1400, 1530, 1900];
        var accepted = Task.FromResult(true);
        List<double> slots = [], linked = [], second = [];
        for (int round = 0; round <= rounds; round++)
        for (int pass = 0; pass < 20; pass++)
        {
            for (int i = 0; i < cases.Length; i++)
            {
                int mask = 0;
                long start = Stopwatch.GetTimestamp();
                for (int slot = 0; slot < TeamBattleHud.Slots; slot++)
                    if (TeamBattleHud.Ready(images[i], false, slot) != null) mask |= 1 << slot;
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (mask != cases[i].Mask) throw new InvalidDataException($"{cases[i].File}: {mask}");
                if (round != 0) slots.Add(ms);
                start = Stopwatch.GetTimestamp();
                var point = TeamBattleHud.Ready(images[i], false, 1);
                ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                ScreenPoint? expected = (cases[i].Mask & 2) == 0 ? null : new(634, 618);
                if (point != expected) throw new InvalidDataException(cases[i].File);
                if (round != 0) linked.Add(ms);
            }
            weapon.Reset();
            long origin = Qpc.Now;
            int offers = 0;
            for (int i = 0; i < times.Length; i++)
            {
                var image = i is 0 or 5 or 6 ? images[^2] : images[^1];
                var offer = weapon.Observe(image, i == 0 ? main : null, origin + Qpc.Milliseconds(times[i]), outerSlotsOnly: true);
                if (offer is null) continue;
                if (offer != main) throw new InvalidDataException("Unexpected second stage target.");
                offers |= 1 << i;
                weapon.Accepted(main, accepted);
            }
            double elapsed = Stopwatch.GetElapsedTime(origin).TotalMilliseconds;
            if (offers != 0b10101) throw new InvalidDataException($"Unexpected weapon timing: {offers}");
            if (round != 0) second.Add(elapsed);
        }
        return new { slots = Summary(slots), linked = Summary(linked), secondStageSequence = Summary(second) };
    }

    private async Task<object> Race(bool offlineCpu)
    {
        const string start = "2026-12-12/race-settlement/";
        const string roof = "2026-12-13/race-tall-roof/";
        Mat[] racing = [Read(start + "opening-racing.png"), Read(roof + "continuous-blue-lane.jpg"),
            Read(roof + "gap-approach.jpg"), Read(roof + "gap-near.jpg")];
        using var model = await WeekendModel.Open(Path.Combine(assets, "weekend-matcher"), offlineCpu);
        using var vision = new WeekendVision(assets, model);
        List<double> changed = [], repeated = [];
        // The input is a 20 Hz replay. Cold inference or a busy host must not
        // turn a short HUD transition into a 350 ms respawn. Timings below use wall time.
        FrameStamp Next() => new(++sequence, 1, sequence * Qpc.Milliseconds(50));
        for (int round = 0; round <= rounds; round++)
        for (int i = 0; i < racing.Length; i++)
        for (int repeat = 0; repeat < 2; repeat++)
        {
            var frame = Next();
            long startTime = Qpc.Now;
            var screen = vision.Read(frame, racing[i], checkLanding: false);
            double ms = Stopwatch.GetElapsedTime(startTime).TotalMilliseconds;
            if (screen.Frame != frame || screen.Phase != WeekendPhase.Race || !screen.Scores.Has("race-distance") ||
                screen.Scores.Has("race-effect") != (i < 2) || screen.Scores.Peaks.Length != 0)
                throw new InvalidDataException($"Race frame {i}: {screen.Phase}, {string.Join(',', screen.Scores.Markers)}");
            if (round == 0 && repeat == 1)
            {
                var landing = vision.Read(frame, racing[i]);
                if ((screen with { GroundSlideVisible = landing.GroundSlideVisible }) != landing)
                    throw new InvalidDataException($"Race frame {i}: skipping landing changed the HUD decision.");
            }
            if (round != 0) (repeat == 0 ? changed : repeated).Add(ms);
        }
        foreach (var (file, expected) in new[] { ("result", WeekendPhase.Result), ("lobby", WeekendPhase.Lobby),
            ("profile", WeekendPhase.ResultProfile) })
        {
            vision.Read(Next(), racing[0]);
            var screen = vision.Read(Next(), Read(start + file + ".png"));
            if (screen.Phase != expected) throw new InvalidDataException($"{file}: {screen.Phase}");
        }
        return new { model.Backend, changed = Summary(changed), repeated = Summary(repeated) };
    }

    private async Task<object> BrawlCombat(bool offlineCpu)
    {
        byte[] Capture(string name)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, "tests/fixtures/evidence", Brawl + name));
            if (image.Size() != new Size(FrameLoop.Width, FrameLoop.Height)) throw new InvalidDataException(name);
            return SimulationReplay.ToCapture(image);
        }
        string[] files = ["185-survival/flat.png", "185-survival/ninjutsu-lower.png", "185-survival/ninjutsu-sealed.png",
            "185-survival/ninjutsu-spent.png", "185-rope/above.png", "185-rope/below.png", "185-rope/ground.png",
            "152-live/battle.png", "152-live/card-hud-single.png", "152-live/card-hud-double.png",
            "185-survival/wallet-ring-ready.jpg", "185-survival/spikes-near.png"];
        var captures = files.Select(Capture).ToArray();
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var models = await WeekendActivityModels.Open(assets, "brawl", offlineCpu);
        using var policy = new WeekendBrawl(assets, ocr, "unlimited", new(), _ => { }, () => { },
            () => new(2026, 12, 5, 12, 30, 0, TimeSpan.FromHours(8)), models: models);
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        if (!touch.TryStamp(++sequence, out var frame)) throw new InvalidOperationException();
        policy.Recognize(frame, Capture("152-live/queue.png"));
        policy.Decide(frame, touch);
        List<double> samples = [];
        for (int round = 0; round <= rounds; round++)
        for (int i = 0; i < captures.Length; i++)
        {
            if (!touch.TryStamp(++sequence, out frame)) throw new InvalidOperationException();
            long start = Qpc.Now;
            policy.Recognize(frame, captures[i]);
            double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
            if (policy.CaptureMode != CaptureContext.Combat)
                throw new InvalidDataException($"{files[i]}: {policy.CaptureMode}");
            if (round != 0) samples.Add(ms);
        }
        return new { models.Backend, recognize = Summary(samples) };
    }
}
