using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class PrimaryNinjutsuTests : IDisposable
{
    private readonly DirectoryInfo assets = Directory.CreateTempSubdirectory("primary-ninjutsu-");
    private readonly Mat frame = new(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
    private readonly Mat icon = new(40, 40, MatType.CV_8UC1, Scalar.All(25));
    private readonly CharacterNinjutsu character;
    private static readonly ScreenPoint Gauge = new(82, 338);

    public PrimaryNinjutsuTests()
    {
        Cv2.Rectangle(icon, new Rect(6, 8, 14, 25), Scalar.All(207), -1);
        Cv2.Circle(icon, new Point(31, 14), 6, Scalar.All(155), -1);
        var path = assets.CreateSubdirectory(Path.Combine("abyss", "ninjutsu"));
        Assert.True(Cv2.ImWrite(Path.Combine(path.FullName, "pepper.png"), icon));
        character = new(assets.FullName, new());
    }

    [Theory]
    [InlineData(1.0)]
    [InlineData(.70)]
    [InlineData(.78)]
    [InlineData(.89)]
    public void MatchesEachScaleToTheInclusiveCenterTolerance(double scale)
    {
        foreach (var offset in new[] { -9, -8, -7, 0, 7, 8, 9 })
        {
            frame.SetTo(Scalar.Black);
            Draw(new(Gauge.X + offset, Gauge.Y - offset), scale);
            Assert.Equal(Math.Abs(offset) <= 8, character.IsPepper(frame, Gauge));
        }
        frame.SetTo(Scalar.Black);
        Draw(new(58 - 14, 65 + 14), scale);
        character.ObserveNinja(frame, Qpc.Now);
        Assert.True(character.LowerPrimary);
    }

    [Fact]
    public void AStrongerOffCenterScaleStillDisqualifiesTheCharacter()
    {
        Draw(new(Gauge.X + 8, Gauge.Y + 8), 1);
        Cv2.Rectangle(frame, new Rect(Gauge.X - 3, Gauge.Y, 4, 6), Scalar.Black, -1);
        Assert.True(character.IsPepper(frame, Gauge));
        Draw(new(Gauge.X - 30, Gauge.Y - 30), .70);
        Assert.False(character.IsPepper(frame, Gauge));
    }

    [Fact]
    public void IdenticalEarlierCharacterStillWinsATie()
    {
        Draw(Gauge, 1);
        Assert.True(Cv2.ImWrite(Path.Combine(assets.FullName, "abyss", "ninjutsu", "weili.png"), icon));
        using var tied = new CharacterNinjutsu(assets.FullName, new());
        Assert.False(tied.IsPepper(frame, Gauge));
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(15)]
    [InlineData(16)]
    [InlineData(17)]
    public void SmallPreviewKeepsEveryAlignmentAtTheLastVector(int columns)
    {
        using var preview = new TemplatePreview(icon, 2);
        using var gray = new Mat(95, 113, MatType.CV_8UC1);
        using var small = new Mat();
        using var scores = new Mat();
        var area = new Rect(8, 12, 2 * (18 + columns), 70);
        Assert.True(preview.Minimum(.85) > 0);
        for (int dy = 0; dy <= 1; dy++)
        for (int dx = 0; dx <= 1; dx++)
        {
            gray.SetTo(Scalar.All(109));
            using var candidate = new Mat(gray, new Rect(area.Right - 40 - dx, area.Bottom - 40 - dy, 40, 40));
            icon.ConvertTo(candidate, MatType.CV_8U, .03, 109);
            Cv2.Rectangle(candidate, new Rect(6, 9, 6, 9), Scalar.All(109), -1);
            Cv2.MatchTemplate(candidate, icon, scores, TemplateMatchModes.CCoeffNormed);
            double score = scores.At<float>(0, 0);
            Assert.True(score >= .85);
            TemplatePreview.Prepare(gray, small, 2);
            Assert.True(preview.MayMatch(small, area, scores, score));
        }
    }

    private void Draw(ScreenPoint center, double scale)
    {
        using var scaled = icon.Resize(default, scale, scale, InterpolationFlags.Linear);
        using var roi = new Mat(frame, new Rect(center.X - scaled.Width / 2, center.Y - scaled.Height / 2,
            scaled.Width, scaled.Height));
        Cv2.CvtColor(scaled, roi, ColorConversionCodes.GRAY2RGBA);
    }

    public void Dispose()
    {
        character.Dispose();
        icon.Dispose();
        frame.Dispose();
        assets.Delete(true);
    }
}
