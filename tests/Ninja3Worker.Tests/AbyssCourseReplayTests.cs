using System.Diagnostics;
using System.Globalization;
using OpenCvSharp;
using Xunit;
using Xunit.Abstractions;

namespace Ninja3Worker;

public sealed class AbyssCourseReplayTests(ITestOutputHelper output)
{
    [Fact]
    public void ConfirmedGapJumpsButContinuousDeckDoesNot()
    {
        using var flat = new AbyssDungeonCombat();
        using var broken = new AbyssDungeonCombat();
        using var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4,
            new Scalar(125, 146, 200, 255));
        PaintPlatform(0, FrameLoop.Width);
        Assert.Null(flat.ObserveCourse(rgba, Qpc.Milliseconds(1000)));
        Assert.Null(flat.ObserveCourse(rgba, Qpc.Milliseconds(1110)));

        rgba.SetTo(new Scalar(125, 146, 200, 255));
        PaintPlatform(0, 484);
        PaintPlatform(660, FrameLoop.Width);
        Assert.Null(broken.ObserveCourse(rgba, Qpc.Milliseconds(1000)));
        Assert.Equal("pit", broken.ObserveCourse(rgba, Qpc.Milliseconds(1110)));

        void PaintPlatform(int left, int right)
        {
            Cv2.Rectangle(rgba, new Rect(left, 505, right - left, 27), new Scalar(100, 110, 130, 255), -1);
            Cv2.Rectangle(rgba, new Rect(left, 532, right - left, FrameLoop.Height - 532),
                new Scalar(12, 12, 16, 255), -1);
        }
    }

    [Fact]
    public void PreparationRealCourseAvoidsTheWallBeforeImpact()
    {
        string? frames = Environment.GetEnvironmentVariable("NINJA3_ABYSS_COURSE_FRAMES");
        if (string.IsNullOrEmpty(frames)) return;
        using var combat = new AbyssDungeonCombat();
        using var rgba = new Mat();
        var dodges = new List<(int Index, string Kind)>();
        var costs = new List<double>();
        var files = Directory.GetFiles(frames, "*.jpg").Order().Skip(138).Take(26);
        foreach (string path in files)
        {
            string[] stamp = Path.GetFileNameWithoutExtension(path).Split('-');
            using var bgr = Cv2.ImRead(path);
            Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
            int at = (int)(1000 * double.Parse(stamp[1], CultureInfo.InvariantCulture));
            long start = Stopwatch.GetTimestamp();
            var dodge = combat.ObserveCourse(rgba, Qpc.Milliseconds(at));
            costs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (dodge is not null) dodges.Add((int.Parse(stamp[0], CultureInfo.InvariantCulture), dodge));
        }
        output.WriteLine($"Dodge: {string.Join(", ", dodges)}; median/p95 = {costs.Order().ElementAt(costs.Count / 2):F2}/{costs.Order().ElementAt((int)(costs.Count * .95)):F2} ms");
        Assert.DoesNotContain(dodges, d => d.Index <= 153);
        Assert.Contains(dodges, d => d.Index is >= 154 and <= 159);
    }
}
