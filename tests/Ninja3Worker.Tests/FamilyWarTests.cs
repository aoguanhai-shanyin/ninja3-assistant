using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyWarTests
{
    [Fact]
    public void TeamLoadingOnlyExtendsTheConfirmedAdmissionAndStillTimesOut()
    {
        static long At(int ms) => Qpc.Milliseconds(ms);
        Assert.True(FamilyWarActivity.PhaseTimedOut(At(47_000), At(1000), 0, At(106_000), false));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(47_000), At(1000), 0, At(106_000), true));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(85_000), At(1000), 0, At(106_000), true));
        Assert.True(FamilyWarActivity.PhaseTimedOut(At(106_000), At(1000), 0, At(106_000), true));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(85_000), At(83_000), 0, 0, false));
        Assert.False(FamilyWarActivity.PhaseTimedOut(At(85_000), At(1000), At(185_000), 0, false));
    }

    [FamilyWarLoadingReplay]
    public void OnlyTheRealShurikenLoaderExtendsTeamAdmission()
    {
        foreach (string name in new[] { "200044", "200110" }) Assert.True(Recognize(name), name);
        foreach (string name in new[] { "200135", "200418" }) Assert.False(Recognize(name), name);
        using var blank = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(0));
        Assert.False(FamilyWarScreen.IsTeamLoadingScreen(blank));

        static bool Recognize(string name)
        {
            using var bgr = Cv2.ImRead(Path.Combine(LoadingEvidence()!, name + ".jpg"), ImreadModes.Color);
            using var rgba = new Mat();
            Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
            return FamilyWarScreen.IsTeamLoadingScreen(rgba);
        }
    }

    private static string? LoadingEvidence()
    {
        for (DirectoryInfo? root = new(AppContext.BaseDirectory); root is not null; root = root.Parent)
        {
            string path = Path.Combine(root.FullName, "tests", "fixtures", "evidence", "2026-12-13", "family-war-152-loading");
            if (Directory.Exists(path)) return path;
        }
        return null;
    }

    private sealed class FamilyWarLoadingReplayAttribute : FactAttribute
    {
        public FamilyWarLoadingReplayAttribute()
        {
            if (LoadingEvidence() is null) Skip = "缺少本地家族战载入实拍帧。";
        }
    }

    [Theory]
    [InlineData(true, true, true, false, false)]
    [InlineData(false, true, true, true, true)]
    [InlineData(false, true, true, false, false)]
    [InlineData(true, false, true, true, false)]
    [InlineData(true, true, false, false, true)]
    public void FinalCardAloneCannotCompleteRewardCollection(bool head, bool settled, bool collect, bool claimed, bool complete)
    {
        Assert.Equal(complete, FamilyWarActivity.CanFinishSettlement(head, settled, collect, claimed));
    }

    [Fact]
    public void HeadRewardsMustStayClearBeforeCompletion()
    {
        long clearAt = 0, now = Qpc.Now;
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(false, now, ref clearAt));
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(true, now, ref clearAt));
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(false, now + Qpc.Milliseconds(600), ref clearAt));
        long confirmed = now + Qpc.Milliseconds(1_200);
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(true, confirmed, ref clearAt));
        Assert.True(FamilyWarActivity.ConfirmHeadRewards(true, confirmed + Qpc.Milliseconds(1_200), ref clearAt));
    }

    [Theory]
    [InlineData(29, 289, true, true)]
    [InlineData(187, 289, true, true)]
    [InlineData(29, 289, false, false)]
    [InlineData(29, 490, true, false)]
    public void BattlefieldChestAcceptsOnlyTheVerifiedTimerPlacement(int y, int x, bool gold, bool found)
    {
        var folder = Directory.CreateTempSubdirectory("ninja3-war-chest-");
        string assets = Path.Combine(folder.FullName, "family-war");
        Directory.CreateDirectory(assets);
        try
        {
            using var timer = new Mat(26, 113, MatType.CV_8UC1, Scalar.All(215));
            Cv2.PutText(timer, "04:01", new(8, 20), HersheyFonts.HersheySimplex, .56, Scalar.All(32), 2);
            foreach (string name in new[] {"list-back", "list-flag", "all-join", "enter", "battle-chest",
                "empty-slot", "preparation", "single-format", "lock-title", "lock-window", "join-slot"})
            {
                using var unused = new Mat(2, 2, MatType.CV_8UC1, Scalar.All(1));
                Cv2.ImWrite(Path.Combine(assets, name + ".png"), unused);
            }
            Cv2.ImWrite(Path.Combine(assets, "remaining.png"), timer);
            using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.All(20));
            using (var destination = new Mat(rgba, new Rect(x, y, timer.Width, timer.Height)))
                Cv2.CvtColor(timer, destination, ColorConversionCodes.GRAY2RGBA);
            if (gold)
            {
                rgba.Set(y + 22, x + 121, new Vec4b(245, 208, 64, 255));
                rgba.Set(y + 18, x - 131, new Vec4b(245, 208, 64, 255));
            }
            using var screen = new FamilyWarScreen(folder.FullName);
            screen.ReadList(rgba);
            var chest = screen.BattlefieldChest();
            Assert.Equal(found, chest.HasValue);
            if (found) Assert.Equal(new ScreenPoint(y < 70 ? x + 56 - 126 : x + 56, y + 13), chest!.Value);
        }
        finally
        {
            foreach (string file in Directory.EnumerateFiles(assets)) File.Delete(file);
            Directory.Delete(assets);
            folder.Delete();
        }
    }
}
