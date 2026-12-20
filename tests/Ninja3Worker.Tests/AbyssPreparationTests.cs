using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class AbyssPreparationTests
{
    [Fact]
    public void OnlyAPressedChallengeExtendsTheInitialLoadingWindow()
    {
        long start = Qpc.Now;
        long At(int ms) => start + Qpc.Milliseconds(ms);
        var receipt = new TaskCompletionSource<bool>();
        var entry = new AbyssPreparation.ChallengeEntry(start, receipt.Task);
        Assert.True(default(AbyssPreparation.ChallengeEntry).TimedOut(AbyssPhase.Unknown, start, At(35_001)));
        Assert.True(entry.HoldPreparation(At(1300)));
        Assert.True(entry.TimedOut(AbyssPhase.Unknown, start, At(35_001)));
        var rejected = entry with { Receipt = Task.FromResult(false) };
        Assert.False(rejected.HoldPreparation(At(1300)));
        Assert.True(rejected.TimedOut(AbyssPhase.Unknown, start, At(35_001)));

        receipt.SetResult(true);
        Assert.True(entry.HoldPreparation(At(1300)));
        Assert.False(entry.HoldPreparation(At(4000)));
        Assert.True((entry with { Retried = true }).HoldPreparation(At(9000)));
        foreach (AbyssPhase phase in new[] { AbyssPhase.Preparation, AbyssPhase.Rewards, AbyssPhase.Result, AbyssPhase.Relay })
            Assert.True(entry.TimedOut(phase, start, At(35_001)));
        // 185 was still loading at +41 s. A new capture generation cannot renew the deadline.
        Assert.False(entry.TimedOut(AbyssPhase.Unknown, start, At(41_000)));
        Assert.False(entry.TimedOut(AbyssPhase.Unknown, start, At(89_999)));
        Assert.True(entry.TimedOut(AbyssPhase.Unknown, At(86_000), At(90_000)));
    }

    [Fact]
    public void CoinRouteJumpsOnlyForAnApproachingRisingArc()
    {
        using var detector = new AbyssCoinRoute();
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
        Draw(new(378, 318), new(424, 293), new(474, 275));
        Assert.True(detector.HasJumpArc(frame));
        Draw(new(517, 318), new(562, 293), new(612, 275));
        Assert.False(detector.HasJumpArc(frame));
        Draw(new(378, 317), new(424, 317), new(474, 317));
        Assert.False(detector.HasJumpArc(frame));
        Draw(new(378, 441), new(424, 441), new(474, 441));
        Assert.False(detector.HasJumpArc(frame));

        void Draw(params Point[] coins)
        {
            frame.SetTo(Scalar.Black);
            foreach (var coin in coins)
                Cv2.Ellipse(frame, coin, new Size(6, 15), 0, 0, 360, new Scalar(232, 178, 85, 255), -1);
        }
    }

    [Fact]
    public void CoinRouteDistinguishesARaisedWallFromAPit()
    {
        using var detector = new AbyssCoinRoute();
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, new Scalar(15, 15, 15, 255));
        Floor(0, 1280, 500);
        Assert.Equal(AbyssCoinObstacle.None, detector.FindObstacle(frame));
        Floor(530, 1280, 350);
        Assert.Equal(AbyssCoinObstacle.Wall, detector.FindObstacle(frame));

        frame.SetTo(new Scalar(15, 15, 15, 255));
        Floor(0, 476, 500);
        Floor(620, 1280, 500);
        Assert.Equal(AbyssCoinObstacle.Pit, detector.FindObstacle(frame));
        frame.SetTo(Scalar.Black);
        Assert.Equal(AbyssCoinObstacle.None, detector.FindObstacle(frame));

        void Floor(int left, int right, int y)
        {
            Cv2.Rectangle(frame, new Rect(left, y, right - left, 23), new Scalar(82, 82, 82, 255), -1);
            Cv2.Rectangle(frame, new Rect(left, y + 23, right - left, 720 - y - 23), Scalar.Black, -1);
        }
    }

    [Fact]
    public void ConfirmedRewardsOverrideStallDetection()
    {
        Assert.Equal(AbyssPreparation.DungeonDecision.Cleared,
            AbyssPreparation.ReviewDungeon([AbyssReward.Claimed, AbyssReward.Claimed], 2, 0));
        Assert.Equal(AbyssPreparation.DungeonDecision.Wait,
            AbyssPreparation.ReviewDungeon([AbyssReward.Claimed, AbyssReward.Available], 0, 2));
        Assert.Equal(AbyssPreparation.DungeonDecision.Wait,
            AbyssPreparation.ReviewDungeon([AbyssReward.Claimed, AbyssReward.Unknown], 2, 0));
    }

    [Fact]
    public void ConfirmedPendingRewardsOnlyStopWhenProgressStalls()
    {
        AbyssReward[] rewards = [AbyssReward.Claimed, AbyssReward.Pending];
        Assert.Equal(AbyssPreparation.DungeonDecision.Challenge, AbyssPreparation.ReviewDungeon(rewards, 0, 0));
        Assert.Equal(AbyssPreparation.DungeonDecision.Challenge, AbyssPreparation.ReviewDungeon(rewards, 1, 0));
        Assert.Equal(AbyssPreparation.DungeonDecision.Challenge, AbyssPreparation.ReviewDungeon(rewards, 0, 1));
        Assert.Equal(AbyssPreparation.DungeonDecision.SkipZeroContribution, AbyssPreparation.ReviewDungeon(rewards, 2, 0));
        Assert.Equal(AbyssPreparation.DungeonDecision.Recheck, AbyssPreparation.ReviewDungeon(rewards, 0, 2));
    }
}
