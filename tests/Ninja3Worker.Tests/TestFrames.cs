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

    // Inputs with multiple regions store their strips side by side, at the original scale.
    public static Mat Read(string group, string name, params Rect[] regions)
    {
        string path = Path.Combine(Folder(group), name + ".png");
        Assert.True(File.Exists(path), $"Missing required fixture {group}/{name}.png");
        using var input = Cv2.ImRead(path);
        Assert.False(input.Empty(), $"Cannot decode fixture {group}/{name}.png");
        Assert.Equal(regions.Sum(area => area.Width), input.Width);
        Assert.Equal(regions[0].Height, input.Height);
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
