using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RaceBoardTests
{
    private static readonly Scalar Sky = new(45, 158, 209, 255);

    [Fact]
    public void OnlyTheMountainBoardSectionCanActivateRiding()
    {
        using var storage = new Mat(720, 1290, MatType.CV_8UC4, Sky);
        using var rgba = new Mat(storage, new Rect(5, 0, 1280, 720));
        DrawBoard(rgba);
        DrawRider(rgba, 280);
        Assert.False(RaceBoard.IsRiding(rgba, 564));
        Assert.True(RaceBoard.IsRiding(rgba, 565));
        Assert.True(RaceBoard.IsRiding(rgba, 621));
        Assert.False(RaceBoard.IsRiding(rgba, 622));
        Assert.False(RaceBoard.IsRiding(storage, 590));
        using var gray = rgba.CvtColor(ColorConversionCodes.RGBA2GRAY);
        Assert.False(RaceBoard.IsRiding(gray, 590));

        rgba.SetTo(new Scalar(80, 174, 107, 255));
        DrawBoard(rgba);
        DrawRider(rgba, 280);
        Assert.False(RaceBoard.IsRiding(rgba, 590));
    }

    [Fact]
    public void NeitherAnEmptyBoardNorOneAboveTheRunnerIsMounted()
    {
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Sky);
        DrawBoard(rgba);
        Assert.False(RaceBoard.IsRiding(rgba, 590));
        DrawRider(rgba, 450);
        Assert.False(RaceBoard.IsRiding(rgba, 590));
        DrawRider(rgba, 280);
        Assert.True(RaceBoard.IsRiding(rgba, 590));
        Cv2.Rectangle(rgba, new Rect(451, 384, 37, 22), Sky, -1);
        Assert.False(RaceBoard.IsRiding(rgba, 590));
    }

    [Fact]
    public void OnlyAnArrowOnTheSameBoardVetoesTheRider()
    {
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Sky);
        DrawBoard(rgba);
        DrawRider(rgba, 280);
        Cv2.Rectangle(rgba, new Rect(854, 121, 20, 24), Scalar.White, -1);
        Assert.True(RaceBoard.IsRiding(rgba, 590));
        Cv2.Rectangle(rgba, new Rect(554, 321, 20, 24), Scalar.White, -1);
        Cv2.Rectangle(rgba, new Rect(548, 345, 32, 8), Scalar.White, -1);
        Assert.False(RaceBoard.IsRiding(rgba, 590));
    }

    [Theory]
    [InlineData(480, 98)]
    [InlineData(528, 130)]
    public void TheCrestRequiresAWheelDeckAndBlackTipButCannotStartARide(int x, int y)
    {
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Sky);
        var gold = new Scalar(255, 199, 51, 255);
        Cv2.Rectangle(rgba, new Rect(x - 12, y - 18, 120, 8), gold, -1);
        Cv2.Rectangle(rgba, new Rect(x - 56, y - 20, 44, 8), Scalar.Black, -1);
        Assert.False(RaceBoard.IsAirborne(rgba, 612));
        var hub = new Point(x, y);
        Cv2.Circle(rgba, hub, 11, Scalar.Black, -1);
        Cv2.Circle(rgba, hub, 7, gold, -1);
        Cv2.Circle(rgba, hub, 4, Scalar.Black, -1);
        Assert.True(RaceBoard.IsAirborne(rgba, 611));
        Assert.True(RaceBoard.IsAirborne(rgba, 614));
        Assert.False(RaceBoard.IsAirborne(rgba, 610));
        Assert.False(RaceBoard.IsAirborne(rgba, 615));
        Assert.False(RaceBoard.IsAirborne(rgba, 0));
        Assert.False(RaceBoard.IsRiding(rgba, 612));

        using var mounted = new Mat(720, 1280, MatType.CV_8UC4, Sky);
        DrawBoard(mounted);
        DrawRider(mounted, 280);
        var board = new RaceBoard();
        long start = Qpc.Milliseconds(1000);
        Assert.False(board.Active(rgba, 612, start));
        Assert.True(board.Active(mounted, 611, start));
        Assert.False(board.Active(rgba, 612, start - 1));
        Assert.True(board.Active(rgba, 612, start + Qpc.Milliseconds(275)));
        Assert.True(board.Active(rgba, 613, start + Qpc.Milliseconds(540)));
        Assert.False(board.Active(rgba, 613, start + Qpc.Milliseconds(701)));
        Assert.True(board.Active(mounted, 611, start + Qpc.Milliseconds(810)));
        board.Reset();
        Assert.False(board.Active(rgba, 612, start + Qpc.Milliseconds(850)));
        Cv2.Rectangle(rgba, new Rect(x - 56, y - 20, 44, 8), Sky, -1);
        Assert.False(RaceBoard.IsAirborne(rgba, 612));
    }

    private static void DrawBoard(Mat rgba)
    {
        Cv2.Rectangle(rgba, new Rect(488, 396, 156, 12), new Scalar(255, 199, 51, 255), -1);
        Cv2.Rectangle(rgba, new Rect(451, 384, 37, 22), Scalar.Black, -1);
        Cv2.Rectangle(rgba, new Rect(644, 384, 37, 22), Scalar.Black, -1);
    }

    private static void DrawRider(Mat rgba, int y)
    {
        Cv2.Rectangle(rgba, new Rect(530, y, 70, 40), new Scalar(122, 131, 146, 255), -1);
        Cv2.Rectangle(rgba, new Rect(530, y + 40, 70, 40), new Scalar(166, 171, 174, 255), -1);
    }

    private static readonly string[] Mounted =
    [
        "154319-364", "154325-836", "154320-975", "154321-798", "154326-908",
        "154321-523", "154326-638", "145850-815", "151155-407", "151157-056"
    ];
    private static readonly string[] Unmounted =
    [
        "154316-952", "154328-242", "154328-515", "154322-612", "163021-206",
        "163025-942", "145853-443", "145845-143", "145851-784", "154321-254"
    ];
    private static readonly string[] Crest = ["154327-183", "154327-448"];

    [LocalReplay]
    public void MountainRacesSeparateRidesAndFlipsFromPickupsAndReleases()
    {
        foreach (string stamp in Mounted) Check(stamp, true);
        foreach (string stamp in Unmounted) Check(stamp, false);
        foreach (string stamp in Crest) Check(stamp, false);

        static void Check(string stamp, bool expected)
        {
            using var bgr = Cv2.ImRead(Shot(stamp));
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            int progress = RaceSprings.ProgressX(rgba);
            Assert.InRange(progress, 565, 621);
            Assert.True(RaceBoard.IsRiding(rgba, progress) == expected, $"board-{stamp} x{progress} expected riding={expected}");
            if (Crest.Contains(stamp))
            {
                Assert.Equal(stamp == "154327-183" ? 612 : 613, progress);
                Assert.True(RaceBoard.IsAirborne(rgba, progress));
                Assert.False(RaceBoard.IsAirborne(rgba, 0));
            }
            else
                Assert.False(RaceBoard.IsAirborne(rgba, 612), $"board-{stamp} has no board at the crest");
        }
    }

    private static string Shot(string stamp)
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj")))
                return Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-19/race-152", $"board-{stamp}.png");
        return string.Empty;
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Mounted.Concat(Unmounted).Concat(Crest).Any(stamp => !File.Exists(Shot(stamp))))
                Skip = "需要 152 山道滑板实拍。";
        }
    }
}
