using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static async Task<object> VerifyBountyCoinMovement(string repository, string assets)
    {
        const string source = "tests/fixtures/evidence/2026-11-23/bounty-coin-movement/";
        using var reader = new BountyBattleReader(assets, readGroundCoins: true);
        using var otherActivity = new BountyBattleReader(assets);
        var mock = new MockTouch();
        using var touch = new TouchLoop(mock);
        await touch.Initialized;
        var combat = new BountyBattle();
        long seq = 0;
        var observed = new Dictionary<int, BountyBattleScreen>();
        foreach (int id in new[] { 2214, 2219, 2221, 2224, 2230, 2232, 2233, 2240, 2246, 2250 })
        {
            using var pixels = Read(source + $"185-f{id}.png");
            var state = reader.Read(Stamp(), pixels);
            bool coins = id is 2219 or 2221 or 2224 or 2230 or 2233 or 2240;
            BountyTerrain terrain = id == 2250 ? BountyTerrain.Unconfirmed : BountyTerrain.Ground;
            if (state.Terrain != terrain || state.LowCoinBand != coins || otherActivity.Read(Stamp(), pixels).LowCoinBand)
                throw new InvalidOperationException($"185 frame {id}: expected {terrain}, low coins={coins}. Received {state}.");
            observed[id] = state;
        }
        const string second = "tests/fixtures/runtime/frame-worker/20261123-182834-152-daily-candidate/";
        using var low = Read(second + "183018.531.png");
        using var rope = Read(second + "183020.515.png");
        using var room = Read("tests/fixtures/evidence/2026-11-23/instance-login/final-dual-release/instance0-1858/185719.255.png");
        reader.Reset();
        var ropeScreen = reader.Read(Stamp(), rope);
        if (!reader.Read(Stamp(), low).LowCoinBand || ropeScreen.Terrain != BountyTerrain.Rope ||
            reader.Read(Stamp(), room).Active)
            throw new InvalidOperationException("152 low coins, rope transition or exit screen mismatch.");

        Apply(2214);
        Apply(2214);
        if (!SpinWait.SpinUntil(() => Jumps() != 0, 750))
            throw new InvalidOperationException("Ordinary ground did not start the original jump/slide sequence.");
        Apply(2219);
        await Task.Delay(35);
        int jumpsBefore = Jumps(), slideBefore = Slides();
        Apply(2221);
        await Task.Delay(95);
        Apply(2232); // Only two columns remain between the neighboring two-row bands.
        await Task.Delay(110);
        Apply(2233);
        await Task.Delay(60);
        Apply(2240);
        await Task.Delay(60);
        Apply(2246);
        await Task.Delay(135);
        int bandJumps = Jumps() - jumpsBefore, bandSlides = Slides() - slideBefore;
        if (bandJumps != 0 || bandSlides < 2)
            throw new InvalidOperationException($"Unexpected low-band inputs: {bandSlides} slides, {bandJumps} jumps.");
        await Task.Delay(130);
        Apply(2214);
        if (!SpinWait.SpinUntil(() => Jumps() > jumpsBefore, 750))
            throw new InvalidOperationException("Ordinary ground after the band did not resume jumping.");
        Apply(2219);
        Apply(2250);
        combat.Update(ropeScreen with { Frame = Stamp() }, touch);
        await CheckStopped();
        Apply(2214);
        if (!SpinWait.SpinUntil(() => Jumps() > jumpsBefore + 1, 750))
            throw new InvalidOperationException("Ground after rope did not resume the ordinary sequence.");
        combat.Update(reader.Read(Stamp(), room), touch);
        await CheckStopped();
        return new { verified = true, captured185 = observed.Count, bandJumps, bandSlides, ordinaryGroundResumed = true,
            ropeRevoked = true, leavingRevoked = true, otherActivitiesUnchanged = true, secondAccount = 152 };

        async Task CheckStopped()
        {
            await Task.Delay(40);
            int downs = mock.DownCount;
            await Task.Delay(150);
            if (mock.DownCount != downs) throw new InvalidOperationException("Movement survived the terrain transition.");
        }
        void Apply(int id) => combat.Update(observed[id] with { Frame = Stamp() }, touch);
        FrameStamp Stamp()
        {
            if (!touch.TryStamp(++seq, out var stamp)) throw new InvalidOperationException("No replay frame.");
            return stamp;
        }
        int Jumps() => mock.Presses.Count(p => p == new ScreenPoint(1090, 630));
        int Slides() => mock.Presses.Count(p => p == new ScreenPoint(190, 700));
        Mat Read(string path)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, path));
            return image.CvtColor(ColorConversionCodes.BGR2RGBA);
        }
    }
}
