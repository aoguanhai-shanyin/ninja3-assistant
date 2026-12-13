using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaSettlementTests
{
    private const string Results = "tests/fixtures/evidence";
    private const string Dim = "2026-12-03/185-abyss-training/142911-training-result.png";
    private const string OtherBoss = "2026-12-03/185-abyss-training/143111-training-result.png";
    private const string Defeat = "2026-12-10/hayabusa-185/round01-result.png";
    private const string Victory = "2026-12-10/hayabusa-185/round02-victory.png";

    [LocalResults]
    public void RecognizesHayabusaTrainingOutcomesAndRejectsOtherBoss()
    {
        using var view = new HayabusaTrialView(Path.Combine(Repository!, "assets"));
        Assert.False(Read(Dim));
        Assert.False(Read(Defeat));
        Assert.Null(Read(OtherBoss));
        Assert.True(Read(Victory));
        Assert.Null(Read(Victory, new Rect(480, 100, 310, 65)));
        Assert.Null(Read(Victory, new Rect(505, 305, 275, 124)));

        foreach (string result in new[] { Defeat, Victory })
        {
            using var resultImage = Cv2.ImRead(Path.Combine(Repository!, Results, result));
            using var rgba = resultImage.CvtColor(ColorConversionCodes.BGR2RGBA);
            Assert.Equal(new ScreenPoint(495, 679), GameScreenReader.PracticeResultExit(rgba));
            Cv2.Rectangle(rgba, new Rect(705, 655, 157, 45), Scalar.Black, -1);
            Assert.Null(GameScreenReader.PracticeResultExit(rgba));
        }

        bool? Read(string file, Rect? hidden = null)
        {
            using var image = Cv2.ImRead(Path.Combine(Repository!, Results, file));
            if (hidden is { } bounds) Cv2.Rectangle(image, bounds, Scalar.Black, -1);
            using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
            return view.Settlement(rgba);
        }
    }

    private static string? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalResultsAttribute : FactAttribute
    {
        public LocalResultsAttribute()
        {
            if (Repository is not { } root || !File.Exists(Path.Combine(root, "assets/hayabusa-training-win-title.png")) ||
                new[] { Dim, Defeat, OtherBoss, Victory }.Any(file => !File.Exists(Path.Combine(root, Results, file))))
                Skip = "需要本地 185 训练所结算截图和隼白模板。";
        }
    }
}
