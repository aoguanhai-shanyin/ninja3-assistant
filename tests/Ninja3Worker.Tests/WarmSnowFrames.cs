using System.Text.Json;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

internal static class WarmSnowFrames
{
    // Only the observed HUD regions are stored. Restore their original coordinates
    // so the real readers see the same pixels and offsets as a 1280 x 720 frame.
    public static Mat Read(string name)
    {
        Rect[] regions = name switch
        {
            "blood-branch" => [new(0, 0, 256, 720), new(1024, 0, 256, 720)],
            "preleft" or "after-left" or "after-right" or "burst-07" => [new(0, 475, 1280, 245)],
            "owl-four-feathers" => [new(0, 0, 200, 445)],
            _ when name.StartsWith("owl-", StringComparison.Ordinal) => [new(0, 0, 200, 490)],
            _ when name.StartsWith("blood-", StringComparison.Ordinal) => [new(0, 0, 256, 720)],
            _ => [new(0, 0, 1280, 720)]
        };
        return TestFrames.Read("WarmSnow", name, regions);
    }

    public static GameScreenReader CreateReader(Action<string> calibrate)
    {
        // The reader eagerly opens templates for unrelated pages. Give them
        // deterministic noise so they cannot supply positive evidence.
        var assets = Directory.CreateTempSubdirectory("warm-snow-reader-");
        try
        {
            var snow = assets.CreateSubdirectory("warm-snow");
            using var manifest = JsonDocument.Parse(File.ReadAllBytes(
                Path.Combine(TestFrames.Root, "assets", "asset-manifest.json")));
            var random = new Random(20261213);
            var pixels = new byte[16 * 16];
            using var noise = Mat.FromPixelData(16, 16, MatType.CV_8UC1, pixels);
            foreach (var file in manifest.RootElement.GetProperty("files").EnumerateArray())
            {
                string path = file.GetProperty("path").GetString()!;
                string filename = Path.GetFileName(path);
                if (path is not ("training-title.png" or "training-parameters.png" or "startup-home.png" or
                    "battle-slide.png" or "battle-down.png" or "battle-jump.png") &&
                    !(path == "warm-snow/" + filename && filename.EndsWith(".png", StringComparison.Ordinal)))
                    continue;
                random.NextBytes(pixels);
                Assert.True(Cv2.ImWrite(Path.Combine(assets.FullName, path), noise));
            }
            calibrate(snow.FullName);
            return new GameScreenReader(assets.FullName, warmSnow: true);
        }
        finally
        {
            assets.Delete(recursive: true);
        }
    }

    public static void SaveTemplate(string directory, string name, Mat frame, Rect area)
    {
        using var patch = new Mat(frame, area);
        using var gray = patch.CvtColor(ColorConversionCodes.RGBA2GRAY);
        Assert.True(Cv2.ImWrite(Path.Combine(directory, name + ".png"), gray));
    }
}
