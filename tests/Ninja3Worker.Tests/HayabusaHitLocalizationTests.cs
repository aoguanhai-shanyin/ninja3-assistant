using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaHitLocalizationTests
{
    [RecordedBossIcon]
    public void RecordedBossCooldownGlyphRejectsOnlyItsOwnBox()
    {
        var candidate = new PlayerBody(439, 96, 487, 164, .5f);
        foreach (var (name, count, icon) in new[] { ("icons", 29, true), ("controls", 9, false), ("obscured", 2, false) })
        {
            // Four online fights and an independent max08 recording. Controls include airborne sprites aligned to this slot.
            // Two frames with the timer obscured are insufficient to identify the icon by themselves.
            using var strip = Cv2.ImRead(Path.Combine(BossIconFixture!, name + ".png"));
            int height = strip.Height;
            Assert.Equal(count, height / 84);
            using var image = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
            using var slot = new Mat(image, new Rect(430, 87, 68, 84));
            for (int y = 0; y < height; y += 84)
            {
                using var patch = new Mat(strip, new Rect(0, y, 68, 84));
                patch.CopyTo(slot);
                Assert.Equal(icon, HayabusaPlayer.IsStatusIcon(image, false, candidate));
                using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
                Assert.Equal(icon, HayabusaPlayer.IsStatusIcon(rgba, true, candidate));
                Assert.False(HayabusaPlayer.IsStatusIcon(image, false, candidate with { Left = 416, Right = 510 }));
                using var digits = new Mat(image, new Rect(449, 140, 32, 17));
                digits.SetTo(Scalar.Black);
                Assert.False(HayabusaPlayer.IsStatusIcon(image, false, candidate));
            }
        }
    }

    private static string? BossIconFixture
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-10/hayabusa-185/boss-status-bolt");
                if (File.Exists(Path.Combine(path, "icons.png"))) return path;
            }
            return null;
        }
    }

    private sealed class RecordedBossIconAttribute : FactAttribute
    {
        public RecordedBossIconAttribute()
        {
            if (BossIconFixture is null) Skip = "需要 185 实机的角色与首领计时图标回放。";
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyTheVisibleStatusGlyphRejectsASmallDetectionAtItsSlot(bool rgba)
    {
        using var image = new Mat(720, 1280, rgba ? MatType.CV_8UC4 : MatType.CV_8UC3, Scalar.Black);
        var icon = new PlayerBody(213, 123, 254, 177, .59f);
        var blue = rgba ? new Scalar(75, 146, 227, 255) : new Scalar(227, 146, 75);
        Assert.False(HayabusaPlayer.IsStatusIcon(image, rgba, icon));
        Cv2.Line(image, new(233, 127), new(233, 143), blue, 2);
        Cv2.Line(image, new(225, 130), new(241, 139), blue, 2);
        Cv2.Line(image, new(225, 139), new(241, 130), blue, 2);
        Assert.True(HayabusaPlayer.IsStatusIcon(image, rgba, icon));
        Assert.False(HayabusaPlayer.IsStatusIcon(image, rgba, icon with { Left = 186, Right = 278 }));
        Cv2.Rectangle(image, new Rect(220, 123, 28, 24), blue, -1);
        Assert.False(HayabusaPlayer.IsStatusIcon(image, rgba, icon));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TracksUniqueCurrentTorsoWithinItsModelWindow(bool rgba)
    {
        using var tracker = new HayabusaAppearance();
        using var source = new Mat(720, 1280, rgba ? MatType.CV_8UC4 : MatType.CV_8UC3, Scalar.All(15));
        using var current = source.Clone();
        var player = new PlayerBody(380, 360, 460, 460, .8f);
        var rect = new Rect(394, 380, 52, 60);
        using var torso = new Mat(source, rect);
        Cv2.Randu(torso, Scalar.All(0), Scalar.All(255));
        tracker.Remember(At(0), source, rgba, player);
        Assert.Null(tracker.Find(At(40), current, rgba));
        using (var shifted = new Mat(current, new Rect(414, 370, rect.Width, rect.Height))) torso.CopyTo(shifted);
        var recovered = Assert.IsType<PlayerBody>(tracker.Find(At(80), current, rgba));
        Assert.Equal(400, recovered.Left);
        Assert.Equal(350, recovered.Top);
        Assert.Null(tracker.Find(At(221), current, rgba));
        Assert.Null(tracker.Find(At(80) with { Generation = 2 }, current, rgba));
        using (var another = new Mat(current, new Rect(355, 370, rect.Width, rect.Height))) torso.CopyTo(another);
        Assert.Null(tracker.Find(At(100), current, rgba));
        tracker.Reset();
        Assert.Null(tracker.Find(At(100), source, rgba));

        static FrameStamp At(int ms) => new(ms + 1, 1, Qpc.Milliseconds(1000 + ms));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RecoversOnlyFromVisibleTroughNearLastPlayer(bool rgba)
    {
        using var image = new Mat(720, 1280, rgba ? MatType.CV_8UC4 : MatType.CV_8UC3, Scalar.All(0));
        var recent = new PlayerBody(603, 410, 683, 490, .8f);
        var red = rgba ? new Scalar(210, 10, 10, 255) : new Scalar(10, 10, 210);
        Cv2.Line(image, new(631, 380), new(655, 380), red);
        Assert.Null(HayabusaHealthBar.FromHitFlash(image, rgba, recent));
        Cv2.Line(image, new(631, 390), new(655, 390), red);
        var found = Assert.IsType<PlayerBody>(HayabusaHealthBar.FromHitFlash(image, rgba, recent));
        Assert.InRange((found.Left + found.Right) / 2, 640, 646);
        Assert.Equal(437, (found.Top + found.Bottom) / 2);
        var distant = recent with { Left = 200, Right = 280 };
        Assert.Null(HayabusaHealthBar.FromHitFlash(image, rgba, distant));
    }
}
