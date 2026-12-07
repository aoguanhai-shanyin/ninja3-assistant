using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class AbyssPreparationTests
{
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
