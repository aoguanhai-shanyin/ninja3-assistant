using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaHighestSettingsTests
{
    [SettingsFrames]
    public void HighestSettingsRequireThePanelAndAllFourSelectedControls()
    {
        foreach (var (name, expected) in new (string, bool?)[]
        {
            ("highest-after-tests.png", true), ("hp100-params.png", false),
            ("pre-highest.png", false), ("setup.png", null)
        })
        {
            using var stored = Cv2.ImRead(Path.Combine(Folder!, name));
            using var rgba = stored.CvtColor(ColorConversionCodes.BGR2RGBA);
            Assert.Equal(expected, TrainingProbe.ReadHighestSettings(rgba));
        }
        using var panel = Cv2.ImRead(Path.Combine(Folder!, "highest-after-tests.png"));
        using var highest = panel.CvtColor(ColorConversionCodes.BGR2RGBA);
        // The unselected radio comes from a different option on the same real panel.
        using var unselected = new Mat(highest, new Rect(360, 217, 19, 19));
        foreach (Point center in new Point[] { new(588, 283), new(588, 443), new(367, 552), new(584, 552) })
        {
            using var changed = highest.Clone();
            using var radio = new Mat(changed, new Rect(center.X - 9, center.Y - 9, 19, 19));
            unselected.CopyTo(radio);
            Assert.Equal(false, TrainingProbe.ReadHighestSettings(changed));
        }
    }

    private static string? Folder
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-10/hayabusa-185/training-settings");
                if (Directory.Exists(path)) return path;
            }
            return null;
        }
    }

    private sealed class SettingsFramesAttribute : FactAttribute
    {
        public SettingsFramesAttribute()
        {
            if (Folder is null) Skip = "需要本机训练所关卡设置与卡片固定帧。";
        }
    }
}
