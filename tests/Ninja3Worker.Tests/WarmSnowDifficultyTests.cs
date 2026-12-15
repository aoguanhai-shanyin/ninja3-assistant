using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowDifficultyTests
{
    [Theory]
    [InlineData("0-084839716.png", "DifficultyOpen", 390, 219)]
    [InlineData("1-084849933.png", "DifficultyEarlier", 57, 392)]
    [InlineData("1-084900230.png", "DifficultyEarlier", 57, 392)]
    [InlineData("1-084908950.png", "DifficultySelect", 642, 604)]
    [InlineData("1-084925872.png", "DifficultyKeep", 642, 604)]
    [InlineData("0-084925934.png", "DifficultyKeep", 642, 604)]
    [InlineData("0-084543174.png", "ExistingRun", 0, 0)]
    public void RecognizesFreshDifficultyAndDoesNotInterceptAnExistingRun(
        string file, string expected, int x, int y)
    {
        DirectoryInfo? root = new(AppContext.BaseDirectory);
        while (root is not null && !File.Exists(Path.Combine(root.FullName, "global.json"))) root = root.Parent;
        if (root is null) return;
        var frame = Path.Combine(root.FullName, "tests/fixtures/evidence/2026-12-14/snow-difficulty", file);
        if (!File.Exists(frame)) return;
        using var bgr = Cv2.ImRead(frame);
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root.FullName, "assets"), navigation: true, warmSnow: true);
        var (_, _, run) = reader.ReadWarmSnowFrame(rgba, 3, 3, false, preferCombat: false, difficultyVerified: false);
        if (expected == "ExistingRun")
        {
            Assert.DoesNotContain("Difficulty", run.Stage.ToString());
            return;
        }
        Assert.Equal(expected, run.Stage.ToString());
        Assert.NotNull(run.Point);
        Assert.InRange(run.Point.Value.X, x - 16, x + 16);
        Assert.InRange(run.Point.Value.Y, y - 16, y + 16);
    }
}
