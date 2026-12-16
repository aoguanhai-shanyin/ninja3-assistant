using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendPerformanceTests
{
    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(580)]
    public void PlayerColorsMatchOriginalThresholdsAcrossPaddedRows(int width)
    {
        const int height = 57;
        using var storage = new Mat(height, width + 12, MatType.CV_8UC4);
        using var region = storage.SubMat(new Rect(5, 0, width, height));
        using var mask = new Mat();
        var random = new Random(1447);
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
            region.Set(y, x, new Vec4b((byte)random.Next(256), (byte)random.Next(256),
                (byte)random.Next(256), (byte)random.Next(256)));
        Vec4b[] edges = [new(149, 120, 3, 255), new(150, 95, 0, 0), new(150, 94, 0, 0),
            new(150, 39, 0, 0), new(150, 40, 0, 0), new(252, 240, 0, 0), new(253, 240, 125, 0),
            new(255, 241, 125, 255), new(255, 240, 126, 0), new(175, 190, 125, 0), new(175, 189, 125, 0)];
        for (int i = 0; i < edges.Length; i++) region.Set(i, width - 1, edges[i]);
        foreach (bool brawl in new[] { true, false })
        {
            RaceAvoidance.PlayerMask(region, mask, brawl);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                var p = region.At<Vec4b>(y, x);
                int r = p.Item0, g = p.Item1, b = p.Item2;
                bool original = r >= 150 && g >= (brawl ? 95 : 40) && g <= (brawl ? 255 : 240) && b <= 125 &&
                    (r * 20 > g * 21 && g > b || brawl && g >= r && r - b >= 50 && g - b >= 65);
                Assert.Equal(original ? (byte)255 : (byte)0, mask.At<byte>(y, x));
            }
        }
    }

    [Theory]
    [InlineData(72, 125)]
    [InlineData(78, 155)]
    [InlineData(88, 175)]
    [InlineData(89, 225)]
    public void SpikePreviewRetainsMatchesAtBothEndsOfSearch(int width, int height)
    {
        var directory = Directory.CreateTempSubdirectory("race-spike-");
        try
        {
            const int floor = 530, runner = 475;
            string path = Path.Combine(directory.FullName, "spike.png");
            using var source = new Mat(height, width, MatType.CV_8UC1);
            var random = new Random(147);
            for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
                source.Set(y, x, (byte)random.Next(256));
            Cv2.ImWrite(path, source);
            using var avoidance = new RaceAvoidance(brawl: true, spikeImage: path);
            using var screen = new Mat(720, 1280, MatType.CV_8UC1, Scalar.Black);
            Assert.Null(avoidance.FindSpike(screen, floor, runner));
            int left = runner + 12 - width * 24 / 100, right = runner + 375 - width * 79 / 100;
            foreach (var (x, bottom) in new[] { (left, floor - 23), (right, floor + 32) })
            {
                screen.SetTo(Scalar.Black);
                using var region = screen.SubMat(new Rect(x, bottom - height, width, height));
                source.CopyTo(region);
                Assert.Equal(new ScreenPoint(x, bottom), avoidance.FindSpike(screen, floor, runner));
            }
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
