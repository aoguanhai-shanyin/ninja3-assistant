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
        var terrain = Directory.GetFiles(TestFrames.Folder("AbyssCourse"), "*.png").Order().ToArray();
        Replay(terrain, cropped: true);
        if (Environment.GetEnvironmentVariable("NINJA3_ABYSS_COURSE_FRAMES") is { Length: > 0 } folder)
            Replay(Directory.GetFiles(folder, "*.jpg").Order().Skip(138).Take(26).ToArray(), cropped: false);
    }

    private void Replay(string[] files, bool cropped)
    {
        Assert.Equal(26, files.Length);
        using var combat = new AbyssDungeonCombat();
        var dodges = new List<(int Index, string Kind)>();
        var costs = new List<double>();
        int previous = 0;
        for (int i = 0; i < files.Length; i++)
        {
            string stem = Path.GetFileNameWithoutExtension(files[i]);
            string[] stamp = stem.Split('-');
            int index = int.Parse(stamp[0], CultureInfo.InvariantCulture);
            int at = (int)(1000 * decimal.Parse(stamp[1], CultureInfo.InvariantCulture));
            Assert.Equal(138 + i, index);
            Assert.True(at > previous);
            previous = at;
            // The fixed camera reads only grayscale terrain, including the bottom of drops.
            using var rgba = cropped
                ? TestFrames.Read("AbyssCourse", stem, new Rect(144, 280, 672, 440))
                : ReadOriginal(files[i]);
            long start = Stopwatch.GetTimestamp();
            var dodge = combat.ObserveCourse(rgba, Qpc.Milliseconds(at));
            costs.Add(Stopwatch.GetElapsedTime(start).TotalMilliseconds);
            if (dodge is not null) dodges.Add((index, dodge));
        }
        output.WriteLine($"Dodge: {string.Join(", ", dodges)}; median/p95 = {costs.Order().ElementAt(costs.Count / 2):F2}/{costs.Order().ElementAt((int)(costs.Count * .95)):F2} ms");
        Assert.DoesNotContain(dodges, d => d.Index <= 153);
        Assert.Contains(dodges, d => d.Index is >= 154 and <= 159);
    }

    private static Mat ReadOriginal(string path)
    {
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
    }
}
