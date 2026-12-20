using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

internal static class TestFrames
{
    public static string Root { get; } = FindRoot();

    private static string FindRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir != null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj"))) return dir.FullName;
        throw new DirectoryNotFoundException("Cannot locate the Worker project.");
    }

    public static string Folder(string group) => Path.Combine(Root, "tests", "Ninja3Worker.Tests", "Fixtures", group);

    // Progress rows 39 and 51, 12 px map and wall grids, and the 4 px crest grid.
    public static Mat ReadSpring(string name) =>
        Read("RaceTerrain", $"spring-{name}", new Rect(132, 39, 1032, 439));

    // Both weapon rims (radius 56), the second-stage timer 82 px above the
    // centre and the charge badge must be read from the same capture.
    public static Mat ReadWeapons(string group, string name, bool includeBossBar = false)
    {
        Rect left = new(324, 546, 113, 139), right = new(844, 546, 113, 139);
        return includeBossBar
            ? Read(group, name, left, right, new Rect(450, 62, 376, 24))
            : Read(group, name, left, right);
    }

    // Store regions side by side at their original scale, padding shorter ones below.
    public static Mat Read(string group, string name, params Rect[] regions)
    {
        string path = Path.Combine(Folder(group), name + ".png");
        Assert.True(File.Exists(path), $"Missing required fixture {group}/{name}.png");
        using var input = Cv2.ImRead(path);
        Assert.False(input.Empty(), $"Cannot decode fixture {group}/{name}.png");
        Assert.Equal(regions.Sum(area => area.Width), input.Width);
        Assert.Equal(regions.Max(area => area.Height), input.Height);
        var frame = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(0, 0, 0, 255));
        int offset = 0;
        foreach (Rect area in regions)
        {
            using var from = input.SubMat(new Rect(offset, 0, area.Width, area.Height));
            using var to = frame.SubMat(area);
            Cv2.CvtColor(from, to, ColorConversionCodes.BGR2RGBA);
            offset += area.Width;
        }
        return frame;
    }
}
