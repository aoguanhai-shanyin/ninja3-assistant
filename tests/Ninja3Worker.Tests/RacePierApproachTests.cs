using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class RacePierApproachTests
{
    [Theory]
    [InlineData("first", 464, 811, false)]     // 152 13:03:49.216
    [InlineData("near", 464, 677, false)]      // 152 13:03:49.715
    [InlineData("passing", 464, 344, false)]   // 152 13:03:50.216
    [InlineData("between", 466, 0, false)]     // 152 13:03:50.715
    [InlineData("entry", 467, 1050, false)]    // 152 13:03:52.216
    [InlineData("far", 468, 831, false)]       // 152 13:03:52.716
    [InlineData("high", 468, 680, false)]      // 152 13:03:53.216
    [InlineData("tail", 469, 0, false)]        // 152 13:03:54.215
    [InlineData("takeoff", 490, 730, true)]    // 152 13:04:08.216
    [InlineData("fast", 467, 973, false)]      // 185 13:13:14.941
    [InlineData("air", 469, 586, false)]       // 185 13:13:15.276
    [InlineData("flying", 493, 701, false)]    // 185 13:13:25.940
    [InlineData("land", 493, 492, true)]       // 185 13:13:26.279
    [InlineData("rope", 459, -1, false)]       // 152 12:27:09.215
    [InlineData("walk", 471, 720, true)]       // 152 12:31:53.216
    [InlineData("passed", 472, 350, false)]    // 152 12:31:53.715
    [InlineData("row", 485, 546, true)]        // 185 12:45:14.730
    public void MeasureTheFirstSpikeAndVerifyFootContactEvenWhenSlideIsLit(
        string name, int progress, int edge, bool jump)
    {
        using var image = Read(name);
        Assert.Equal(edge, RaceSeaObstacles.PierEdge(image, progress, true, out bool detected));
        Assert.Equal(jump, detected);
        Assert.Equal(edge, RaceSeaObstacles.PierEdge(image, progress, false, out bool disabled));
        Assert.False(disabled);
    }

    [Fact]
    public void TwoRealRowsRemainProtectedAsTheLastPostPassesUnderTheRunner()
    {
        var course = new RacePierApproach();
        long start = Qpc.Now;
        void Observe(string name, int x, int ms, bool slide)
        {
            using var image = Read(name);
            Assert.True(course.Read(image, x, start + Qpc.Milliseconds(ms), true, slide));
            Assert.False(course.WantsJump);
        }

        // 152 was already airborne before each row. Neither of the two
        // isolated last posts should allow the skating cycle to resume.
        Observe("first", 464, 0, false);
        Observe("near", 464, 499, false);
        Observe("passing", 464, 1000, false);
        Observe("between", 466, 1499, true);
        Observe("entry", 467, 3000, false);
        Observe("far", 468, 3500, true);
        Observe("high", 468, 4000, true);
        Observe("tail", 469, 4999, true);
        using var last = Read("tail");
        Assert.False(RaceSeaObstacles.HasRisingSpikes(last, 469));
        Assert.False(course.Read(last, 469, start + Qpc.Milliseconds(6500), true, true));
    }

    [Fact]
    public void SimulatedGroundContactOnTheTwoMissedRowsWaitsForEachLeadingSpike()
    {
        // Keep the actual 152 timings, overhead, deck and posts. Simulate
        // walking into each row using the runner from 12:31:53.216.
        using var walk = Read("walk");
        var feet = new Rect(279, 425, 256, 53);
        using var source = walk.SubMat(feet);
        var course = new RacePierApproach();
        long start = Qpc.Now;
        void Observe(string name, int x, int ms, bool onDeck, bool expectedJump)
        {
            using var image = Read(name);
            if (onDeck)
            {
                using var target = image.SubMat(feet);
                source.CopyTo(target);
            }
            long at = start + Qpc.Milliseconds(ms);
            Assert.True(course.Read(image, x, at, true, onDeck));
            Assert.Equal(expectedJump, course.WantsJump);
            if (expectedJump) course.Submitted(x, at);
        }

        Observe("first", 464, 0, true, false);
        Observe("near", 464, 499, true, true);
        Observe("passing", 464, 1000, false, false);
        Observe("between", 466, 1499, false, false);
        Observe("entry", 467, 3000, false, false);
        Observe("far", 468, 3500, true, false);
        Observe("high", 468, 4000, true, true);
        Observe("tail", 469, 4999, false, false);
    }

    [Fact]
    public void ARejectedPairCanRetryButASubmittedPairWaitsForTheNextRow()
    {
        var course = new RacePierApproach();
        long start = Qpc.Now;
        long At(int ms) => start + Qpc.Milliseconds(ms);
        using var air = Read("flying");
        using var land = Read("land");
        Assert.True(course.Read(air, 493, start, true, true));
        Assert.False(course.WantsJump);
        Assert.True(course.Read(land, 493, At(339), true, true));
        Assert.True(course.WantsJump);
        Assert.True(course.Read(land, 493, At(339), true, true));
        Assert.False(course.WantsJump);
        Assert.True(course.Read(land, 493, At(370), true, true));
        Assert.True(course.WantsJump);
        course.Submitted(493, At(370));
        Assert.False(course.WantsJump);
        Assert.True(course.Read(land, 493, At(970), true, true));
        Assert.False(course.WantsJump);

        // Simulate two successive rows with independently captured deck images.
        course.Reset();
        using var walk = Read("walk");
        using var passed = Read("passed");
        using var next = Read("row");
        Assert.True(course.Read(walk, 471, At(1100), true, true));
        Assert.True(course.WantsJump);
        course.Submitted(471, At(1100));
        Assert.True(course.Read(passed, 472, At(1599), true, true));
        Assert.False(course.WantsJump);
        Assert.True(course.Read(next, 475, At(2600), true, true));
        Assert.True(course.WantsJump);
    }

    [Fact]
    public void TheRouteRequiresClearHeadroomAndContinuousDeckOnTheCurrentFrame()
    {
        using var image = Read("takeoff");
        var course = new RacePierApproach();
        long start = Qpc.Now;
        Assert.True(course.Read(image, 490, start, true, true));
        Assert.True(course.WantsJump);
        // Synthetic red charge across the two-tap arc.
        Cv2.Rectangle(image, new Rect(612, 180, 25, 32), new Scalar(142, 35, 16, 255), -1);
        Assert.True(course.Read(image, 490, start + Qpc.Milliseconds(48), true, true));
        Assert.False(course.WantsJump);
        Cv2.Rectangle(image, new Rect(540, 490, 40, 34), new Scalar(8, 161, 225, 255), -1);
        Assert.False(course.Read(image, 490, start + Qpc.Milliseconds(96), true, true));
        Assert.False(course.Active);
    }

    [Fact]
    public void HiddenControlsMissingProgressOrAChangedCourseCannotLaunch()
    {
        using var image = Read("takeoff");
        var course = new RacePierApproach();
        long start = Qpc.Now;
        Assert.False(course.Read(image, 490, start, false, true));
        Assert.False(course.Read(image, 0, start + Qpc.Milliseconds(20), true, true));
        Assert.False(course.Read(image, 449, start + Qpc.Milliseconds(40), true, true));
        Assert.True(course.Read(image, 490, start + Qpc.Milliseconds(60), true, true));
        Assert.True(course.Read(image, 0, start + Qpc.Milliseconds(160), true, true));
        Assert.False(course.WantsJump);
        Assert.False(course.Read(image, 490, start + Qpc.Milliseconds(380), false, true));
        Assert.False(course.Read(image, 496, start + Qpc.Milliseconds(430), true, true));
        Assert.False(course.Read(image, 490, start + Qpc.Milliseconds(400), true, true));
        Assert.False(course.WantsJump);
    }

    // Every sample in the shaft, water, support, runner and overhead grids is
    // packed at its original colour. No UI, account data or source frame is needed.
    private static Mat Read(string name)
    {
        var frame = TestFrames.Read("RaceTerrain", $"sea-pier-row-{name}", new Rect(0, 0, 472, 23));
        var rows = frame.AsRows<Vec4b>();
        for (int i = 0; i < 11; i++)
        for (int j = 0; j < 472; j++)
            rows[382 + 10 * i][264 + 2 * j] = rows[i][j];
        int[] sea = [460, 534, 559], deck = [498, 516, 552];
        for (int i = 0; i < 3; i++)
        {
            for (int j = 0; j < 33; j++)
                rows[sea[i]][320 + 24 * j] = rows[11][33 * i + j];
            for (int j = 0; j < 64; j++)
                rows[deck[i]][324 + 12 * j] = rows[11][99 + 64 * i + j];
        }
        for (int i = 0; i < 14; i++)
        for (int j = 0; j < 64; j++)
            rows[425 + 4 * i][279 + 4 * j] = rows[12 + i / 7][64 * (i % 7) + j];
        for (int i = 0; i < 41; i++)
        for (int j = 0; j < 81; j++)
            rows[138 + 6 * i][438 + 6 * j] = rows[14 + i / 5][81 * (i % 5) + j];
        return frame;
    }
}
