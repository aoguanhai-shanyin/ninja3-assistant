using System.Collections.Concurrent;
using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private readonly record struct PressTiming(double FirstDownMs, double AfterRecognitionMs, ScreenPoint Point, int Downs);
    private sealed class SkillTouch(bool expireFirst) : ITouchDevice
    {
        public readonly ConcurrentQueue<(ScreenPoint Point, long Started)> Casts = new();
        private int attempts;
        public bool TryDown(int finger, int x, int y, long deadline, out long started)
        {
            if (finger == 3 && Interlocked.Increment(ref attempts) == 1 && expireFirst)
                while (Qpc.Now <= deadline) Thread.Sleep(1);
            started = Qpc.Now;
            if (started > deadline) return false;
            if (finger == 3) Casts.Enqueue((new(x, y), started));
            return true;
        }
        public void Up(int finger) { }
    }

    private static async Task<object> VerifyBountyNinjutsu(string repository, string assets)
    {
        const string run = "tests/fixtures/runtime/frame-worker/20261123-160752-stability-clean-cycle/";
        const string old = "tests/fixtures/evidence/2026-11-17/bounty-combat-recognition/";
        using var reader = new BountyBattleReader(assets);
        using var rope = Read(run + "161110.863.png");
        using var ready = Read(run + "161113.859.png");
        using var spent = Read(run + "161119.863.png");
        using var partialTop = Read("tests/fixtures/runtime/daily-cleanup/runs/20261119-134910-075600-bounty-A/0031-battle.png");
        using var beforeEffect = Read(old + "live-2645.png");
        using var afterEffect = Read(old + "live-2648.png");
        var timing = new Timing();
        for (int i = 0; i < 100; i++)
        {
            long start = Qpc.Now;
            reader.Read(new(i + 1, 1, start), ready);
            timing.Record(start, Qpc.Now);
        }
        var normal = await FirstPress(false, false);
        var cold = await FirstPress(true, false);
        var retry = await FirstPress(false, true);
        reader.Reset();
        var history = new[] { rope, ready, spent, partialTop, beforeEffect, afterEffect }.Select((mat, i) =>
        {
            return reader.Read(new(i + 1, 1, Qpc.Now), mat).Ninjutsu;
        }).ToArray();
        if (normal.Downs != 1 || cold.Downs != 1 || retry.Downs != 1 ||
            !history.SequenceEqual(new ScreenPoint?[] { null, new(74, 376), null, null, new(74, 376), null }))
            throw new InvalidOperationException($"Incorrect ready, cooling, or repeated cast: {string.Join(", ", history)}.");
        reader.Reset();
        const string practice = "tests/fixtures/evidence/2026-11-23/bounty-ninjutsu/practice-raw-";
        using var entrance = Read(practice + "1189.jpg");
        using var portrait = Read(practice + "1190.jpg");
        var preceding = reader.Read(new(1, 1, Qpc.Now), entrance);
        var named = reader.Read(new(2, 1, Qpc.Now), portrait);
        if (preceding.Terrain == BountyTerrain.Boss || named.Terrain != BountyTerrain.Boss || named.Ninjutsu != new ScreenPoint(74, 335))
            throw new InvalidOperationException("Expected the named boss to become eligible exactly as both its name and portrait appeared.");
        await CheckRearm();
        int followUpPresses = await CheckFollowUps();
        return new { verified = true, normal, firstBossFrame = cold, expiredFirstPress = retry,
            points = history, namedBossAtVideoFrame = 1190, freshChargeRearmed = true, staleFrameRejected = true, followUpPresses,
            sampledReader = timing.Snapshot() };

        async Task<int> CheckFollowUps()
        {
            const string chain = "tests/fixtures/evidence/2026-11-23/bounty-ninjutsu/chain-185/";
            using var opening = Read(chain + "2405.jpg");
            using var feathers = Read(chain + "2460.jpg");
            using var next = Read(chain + "2500.jpg");
            using var expired = Read(chain + "2730.jpg");
            using var partlyCharged = Read("tests/fixtures/runtime/frame-worker/20261123-182834-152-daily-candidate/183018.531.png");
            var device = new SkillTouch(false);
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            var combat = new BountyBattle();
            reader.Reset();
            long seq = 0;
            BountyBattleScreen Observe(Mat img)
            {
                touch.TryStamp(++seq, out var frame);
                return reader.Read(frame, img);
            }
            var first = Observe(opening);
            var partial = Observe(partlyCharged);
            if (first.Ninjutsu is not { } top || top.Y > 110 || partial.Ninjutsu is not null)
                throw new InvalidOperationException($"Partial and full initial skill rings were not distinguished: {first}, {partial}.");
            combat.Update(Observe(opening), touch);
            if (!SpinWait.SpinUntil(() => device.Casts.Count == 1, 500)) throw new InvalidOperationException("Initial cast missing.");
            for (int i = 0; i < 3; i++)
            {
                if (i > 0) await Task.Delay(115);
                var frame = Observe(i % 2 == 0 ? feathers : next);
                if (frame.FollowUpNinjutsu is not { X: >= 78 and <= 90, Y: >= 332 and <= 352 })
                    throw new InvalidOperationException("A lit follow-up charge was not located.");
                combat.Update(frame, touch);
                if (!SpinWait.SpinUntil(() => device.Casts.Count == i + 2, 500)) throw new InvalidOperationException("Follow-up input missing.");
            }
            await Task.Delay(120);
            using var empty = next.Clone();
            Cv2.Rectangle(empty, new Rect(143, 275, 54, 125), Scalar.Black, -1);
            if (Observe(empty).FollowUpNinjutsu is not null)
                throw new InvalidOperationException("The chain icon alone was mistaken for an available charge.");
            var end = Observe(expired);
            if (end.Ninjutsu is not null || end.FollowUpNinjutsu is not null) throw new InvalidOperationException("Spent skill remained active.");
            combat.Update(end, touch);
            await Task.Delay(45);
            if (device.Casts.Count != 4) throw new InvalidOperationException("Spent skill was pressed.");
            return device.Casts.Count - 1;
        }

        async Task<PressTiming> FirstPress(bool startAtBoss, bool expire)
        {
            reader.Reset();
            var combat = new BountyBattle();
            var device = new SkillTouch(expire);
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long sequence = 0;
            if (!startAtBoss) Feed(rope);
            long first = Qpc.Now;
            long firstRecognized = 0;
            for (int slot = 0; slot < 17; slot++)
            {
                long due = first + Qpc.Milliseconds(slot * 33);
                if (due > Qpc.Now) await Task.Delay(Stopwatch.GetElapsedTime(Qpc.Now, due));
                long recognized = Feed(ready);
                if (slot == 0) firstRecognized = recognized;
            }
            await touch.Pause();
            if (!device.Casts.TryPeek(out var down)) throw new InvalidOperationException("Missing SDK-boundary skill press.");
            return new(Math.Round(Stopwatch.GetElapsedTime(first, down.Started).TotalMilliseconds, 2),
                Math.Round(Stopwatch.GetElapsedTime(firstRecognized, down.Started).TotalMilliseconds, 2),
                down.Point, device.Casts.Count);

            long Feed(Mat pixels)
            {
                touch.TryStamp(++sequence, out var stamp);
                var observed = reader.Read(stamp, pixels);
                long recognized = Qpc.Now;
                combat.Update(observed, touch);
                return recognized;
            }
        }

        async Task CheckRearm()
        {
            var device = new SkillTouch(false);
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            var combat = new BountyBattle();
            reader.Reset();
            long sequence = 0;
            Feed(ready);
            if (!SpinWait.SpinUntil(() => device.Casts.Count == 1, 500))
                throw new InvalidOperationException("Did not cast on the first eligible frame.");
            Feed(spent);
            Feed(spent);
            var old = Feed(ready);
            if (!SpinWait.SpinUntil(() => device.Casts.Count == 2, 500))
                throw new InvalidOperationException("A genuinely refreshed ninjutsu failed to rearm.");
            await touch.Pause();
            if (!touch.Resume()) throw new InvalidOperationException("Failed to resume simulation.");
            new BountyBattle().Update(old, touch);
            await Task.Delay(45);
            if (device.Casts.Count != 2) throw new InvalidOperationException("A canceled frame cast ninjutsu.");
            await touch.Pause();

            BountyBattleScreen Feed(Mat image)
            {
                touch.TryStamp(++sequence, out var frame);
                var state = reader.Read(frame, image);
                combat.Update(state, touch);
                return state;
            }
        }

        Mat Read(string path)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, path));
            return image.CvtColor(ColorConversionCodes.BGR2RGBA);
        }
    }
}
