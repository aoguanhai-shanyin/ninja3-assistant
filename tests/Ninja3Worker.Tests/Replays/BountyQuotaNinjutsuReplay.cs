using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static async Task<object> VerifyQuotaNinjutsu(string repository, string assets)
    {
        const string run = "tests/fixtures/runtime/frame-worker/20261123-160752-stability-clean-cycle/";
        const string chain = "tests/fixtures/evidence/2026-11-23/bounty-ninjutsu/chain-185/";
        using var reader = new BountyBattleReader(assets);
        var rope = Read(run + "161110.863.png");
        var ready = Read(run + "161113.859.png");
        var spent = Read(chain + "2730.jpg");
        var followUp = Read(chain + "2460.jpg");
        if (rope.Terrain != BountyTerrain.Rope || ready.Terrain != BountyTerrain.Boss || ready.Ninjutsu is not { } skill ||
            spent.Terrain != BountyTerrain.Boss || spent.Ninjutsu.HasValue || spent.FollowUpNinjutsu.HasValue ||
            followUp.FollowUpNinjutsu is not { } stage)
            throw new InvalidOperationException("Quota replay fixtures no longer show the expected rope, boss and skill states.");

        var cases = await Task.WhenAll(new[] { "normal", "missing-frame", "pause-resume", "leave-boss", "spent" }.Select(Round));
        return new { verified = true, cases };

        async Task<object> Round(string scenario)
        {
            var combat = new BountyBattle();
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long sequence = 0;
            bool capped = scenario != "normal";
            Send(rope);
            Send(spent);
            await Task.Delay(135);
            long first = Send(ready);
            if (!capped)
            {
                Require(SpinWait.SpinUntil(() => Count(skill) == 1, 500), "uncapped skill did not fire on the first frame");
                return new { scenario, initialCasts = Count(skill) };
            }
            await Task.Delay(100);
            Require(Count(skill) == 0, "capped reward did not delay the first cast");
            Require(!device.Presses.Any(p => p.X is 380 or 900),
                "a weapon cast without weapon HUD evidence");
            long charge = first;
            switch (scenario)
            {
                case "missing-frame":
                    Send(spent);
                    await Task.Delay(25);
                    Send(ready);
                    break;
                case "pause-resume":
                    await touch.Pause();
                    Require(touch.Resume(), "failed to resume");
                    charge = Send(ready);
                    break;
                case "leave-boss":
                    Send(rope);
                    charge = Send(ready);
                    break;
                case "spent":
                    Send(spent);
                    await Task.Delay(550);
                    Send(spent);
                    charge = Send(ready);
                    break;
            }
            await Until(first + Qpc.Milliseconds(10_000));
            // Preserve the exact capture time of a frame that spent 10ms in recognition.
            Send(ready, first + Qpc.Milliseconds(9990));
            await Task.Delay(25);
            Require(Count(skill) == 0, "cast on the 9.990 second frame");
            if (charge != first)
            {
                Send(ready, first + Qpc.Milliseconds(10_000));
                await Task.Delay(20);
                Require(Count(skill) == 0, "previous charge survived interruption");
                await Until(charge + Qpc.Milliseconds(10_000));
            }
            Send(ready, charge + Qpc.Milliseconds(10_000));
            Require(SpinWait.SpinUntil(() => Count(skill) == 1, 500), "did not cast on the 10.000 second frame");
            Send(ready);
            if (scenario == "missing-frame")
            {
                Send(followUp);
                Require(SpinWait.SpinUntil(() => Count(stage) == 1, 500), "first follow-up did not fire");
                Send(followUp);
                await Task.Delay(30);
                Require(Count(stage) == 1, "follow-up repeated inside 100ms");
                await Task.Delay(80);
                Send(followUp);
                Require(SpinWait.SpinUntil(() => Count(stage) == 2, 500), "second follow-up did not rearm at 100ms");
            }
            await touch.Pause();
            Require(Count(skill) == 1, "same full charge cast twice");
            return new { scenario, noCastAtMs = 9990, castAtMs = 10000, initialCasts = Count(skill), followUps = Count(stage) };

            long Send(BountyBattleScreen observed, long? capturedAt = null)
            {
                if (!touch.TryStamp(++sequence, out var frame)) throw new InvalidOperationException("Replay paused.");
                if (capturedAt.HasValue) frame = frame with { CapturedAt = capturedAt.Value };
                combat.Update(observed with { Frame = frame }, touch, capped);
                return frame.CapturedAt;
            }
            int Count(ScreenPoint point) => device.Presses.Count(p => p == point);
            void Require(bool pass, string reason)
            {
                if (!pass) throw new InvalidOperationException($"Quota ninjutsu replay ({scenario}): {reason}. Inputs {string.Join(", ", device.Presses)}.");
            }
        }
        static async Task Until(long due)
        {
            while (Qpc.Now < due)
                await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, Stopwatch.GetElapsedTime(Qpc.Now, due).TotalMilliseconds)));
        }
        BountyBattleScreen Read(string file)
        {
            using var source = Cv2.ImRead(Path.Combine(repository, file));
            using var rgba = source.CvtColor(ColorConversionCodes.BGR2RGBA);
            return reader.Read(new(1, 1, Qpc.Now), rgba);
        }
    }
}
