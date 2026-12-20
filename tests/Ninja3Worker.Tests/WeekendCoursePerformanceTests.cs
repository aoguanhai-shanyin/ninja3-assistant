using System.Reflection;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendCoursePerformanceTests
{
    private const BindingFlags Private = BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance;

    [Fact]
    public void PartialGroundWindowsMatchIndependentColumnAveragesWithPadding()
    {
        using var avoidance = new RaceAvoidance(multiplayer: true);
        var make = typeof(RaceAvoidance).GetMethod("MakeContrast", Private)!
            .CreateDelegate<Action<Mat, int, int, int, int>>(avoidance);
        var values = (float[])typeof(RaceAvoidance).GetField("contrast", Private)!.GetValue(avoidance)!;
        using var image = new Mat(721, 1313, MatType.CV_8UC1);
        using var view = image.SubMat(new Rect(5, 1, 1280, 720));
        var rows = view.AsRows<byte>();
        int height = view.Height;
        var random = new Random(152);
        // Vary the start row, SIMD tail and source frame on the same buffers.
        foreach (var (left, width, first, end) in new[]
        {
            (62, 43, 0, 178), (105, 60, 43, 126), (55, 8, 150, 178),
            (31, 7, 1, 32), (125, 59, 60, 140), (105, 60, 50, 53), (300, 20, 177, 178)
        })
        {
            for (int y = 0; y < height; y++) random.NextBytes(rows[y]);
            make(view, left, left + width, first, end);
            for (int i = first; i < end; i++)
            for (int col = left; col < left + width; col++)
            {
                int y = 300 + 2 * i, up = 0, down = 0;
                for (int dy = -20; dy < -5; dy++) up += rows[y + dy][4 * col];
                for (int dy = 15; dy < 40; dy++) down += rows[y + dy][4 * col];
                float expected = up / 15f - down / 25f;
                Assert.Equal(BitConverter.SingleToInt32Bits(expected), BitConverter.SingleToInt32Bits(values[i * 320 + col]));
            }
        }
    }

    [Fact]
    public void ReadyRingKeepsDuplicateSamplesAndTheStrictBrightnessCutoff()
    {
        var ready = typeof(WeekendRace).GetMethod("SpellReady", Private)!.CreateDelegate<Func<Mat, bool>>();
        using var image = new Mat(140, 192, MatType.CV_8UC4);
        using var frame = image.SubMat(new Rect(3, 6, 128, 128));
        var rows = frame.AsRows<Vec4b>();
        int positive = 0, negative = 0;
        var random = new Random(185);
        int height = frame.Height, width = frame.Width;
        for (int trial = 0; trial < 50; trial++)
        {
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                rows[y][x] = new Vec4b(255, (byte)(random.Next(100) < 10 + trial / 2 ? 171 : 170), 244, 255);
            bool expected = false;
            foreach (int radius in new[] { 40, 42, 46 })
            {
                int white = 0;
                for (int i = 0; i < 48; i++)
                for (int offset = -4; offset <= 4; offset++)
                {
                    double angle = i * Math.Tau / 48;
                    int x = 55 + (int)Math.Round((radius + offset) * Math.Cos(angle));
                    int y = 62 + (int)Math.Round((radius + offset) * Math.Sin(angle));
                    if (rows[y][x].Item1 > 170) white++;
                }
                expected |= white >= 108;
            }
            Assert.Equal(expected, ready(frame));
            if (expected) positive++;
            else negative++;
        }
        Assert.True(positive > 0 && negative > 0);
    }
}
