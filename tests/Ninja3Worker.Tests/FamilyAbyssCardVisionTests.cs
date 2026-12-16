using OpenCvSharp;
using Xunit;
using static Ninja3Worker.FamilyAbyssCardVision;

namespace Ninja3Worker;

public sealed class FamilyAbyssCardVisionTests : IDisposable
{
    private readonly DirectoryInfo assets = Directory.CreateTempSubdirectory("abyss-panel-");
    private readonly Mat frame = new(720, 1280, MatType.CV_8UC4, Scalar.Black);
    private readonly Mat shield, equip, remove;
    private readonly FamilyAbyssCardVision reader;

    public FamilyAbyssCardVisionTests()
    {
        var folder = assets.CreateSubdirectory(Path.Combine("abyss", "cards"));
        // Balanced 4x4 blocks give a known correlation when a block is inverted.
        using var blocks = new Mat(16, 16, MatType.CV_8UC1);
        var pixels = blocks.AsSpan<byte>();
        for (int i = 0; i < pixels.Length; i++) pixels[i] = (byte)(i % 2 == 0 ? 64 : 191);
        new Random(1).Shuffle(pixels[(4 * 16 + 12)..]);
        using var icon = blocks.Resize(new Size(64, 64), interpolation: InterpolationFlags.Nearest);
        Assert.True(Cv2.ImWrite(Path.Combine(folder.FullName, "shield-test.png"), icon));
        shield = icon.CvtColor(ColorConversionCodes.GRAY2BGRA);
        equip = Pattern("auto-equip", 117, 40, 2);
        remove = Pattern("auto-remove", 117, 40, 3);
        reader = new(assets.FullName);
        frame.Set(444, 200, new Vec4b(131, 86, 103, 255));
        frame.Set(444, 1100, new Vec4b(131, 86, 103, 255));
        frame.Set(370, 1090, new Vec4b(30, 192, 255, 255));
        frame.Set(45, 1222, new Vec4b(255, 255, 255, 255));
        PaintGrade(120, new Vec4b(180, 180, 180, 255));

        Mat Pattern(string name, int width, int height, int seed)
        {
            using var image = new Mat(height, width, MatType.CV_8UC1);
            new Random(seed).NextBytes(image.AsSpan<byte>());
            Assert.True(Cv2.ImWrite(Path.Combine(folder.FullName, name + ".png"), image));
            return image.CvtColor(ColorConversionCodes.GRAY2BGRA);
        }
    }

    [Fact]
    public void NearbyScoresStillUseTheOriginalThreshold()
    {
        // The 16x12 match starts below the four rows occupied by the group badge.
        // 11 inversions give ~.885 and 12 balanced inversions give .875.
        for (int i = 0; i < 12; i++)
        {
            using var block = shield.SubMat(new Rect(i * 4, 16, 4, 4));
            Cv2.BitwiseNot(block, block);
            if (i < 10) continue;
            Paint(shield, 88, 173);
            Assert.Equal(i == 10 ? Kind.Shield : Kind.Ordinary, reader.Read(frame).Slots[0].Special);
        }
    }

    [Fact]
    public void DetectsAllNineAlignmentsAndReadsTheCurrentCardPositionAndGrade()
    {
        for (int top = 0; top <= 8; top += 4)
        for (int left = 0; left <= 8; left += 4)
        {
            Paint(shield, 120 - 36 + left, 205 - 36 + top);
            Assert.Equal(Kind.Shield, reader.Read(frame).Slots[0].Special);
        }
        PaintGrade(120, default);
        PaintGrade(329, new Vec4b(200, 80, 140, 255));
        using var original = frame.SubMat(new Rect(120 - 36, 205 - 36, 72, 72));
        Paint(original, 329 - 36, 205 - 36);
        var moved = reader.Read(frame);
        Assert.Equal(Grade.Empty, moved.Slots[0].Quality);
        Assert.Equal((329, Grade.Purple, Kind.Shield),
            (moved.Slots[1].X, moved.Slots[1].Quality, moved.Slots[1].Special));
    }

    [Fact]
    public void ArtworkAndButtonsInvalidateIndependentlyOnTheSameBuffer()
    {
        Paint(shield, 88, 173);
        Paint(equip, 1092, 353);
        var first = reader.Read(frame);
        Assert.Equal(Kind.Shield, first.Slots[0].Special);
        Assert.Equal(DetailAction.Equip, first.Auto);
        Paint(remove, 1092, 353);
        var second = reader.Read(frame);
        Assert.Equal(first.Slots[0], second.Slots[0]);
        Assert.Equal(DetailAction.Remove, second.Auto);
        Cv2.Rectangle(frame, new Rect(84, 169, 72, 72), Scalar.Black, -1);
        var third = reader.Read(frame);
        Assert.Equal(Kind.Ordinary, third.Slots[0].Special);
        Assert.NotEqual(first.Slots[0].Fingerprint, third.Slots[0].Fingerprint);
        Assert.Equal(DetailAction.Remove, third.Auto);
    }

    private void Paint(Mat image, int x, int y)
    {
        using var target = frame.SubMat(new Rect(x, y, image.Width, image.Height));
        image.CopyTo(target);
    }

    private void PaintGrade(int x, Vec4b color)
    {
        frame.Set(278, x - 45, color);
        frame.Set(278, x + 45, color);
    }

    public void Dispose()
    {
        reader.Dispose();
        shield.Dispose();
        equip.Dispose();
        remove.Dispose();
        frame.Dispose();
        assets.Delete(recursive: true);
    }
}
