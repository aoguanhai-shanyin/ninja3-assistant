using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowGuanriFrameTests
{
    private static string? Root()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "global.json"))) return dir.FullName;
        return null;
    }

    [Theory]
    [InlineData("preleft", true, false, true)]
    [InlineData("after-left", true, false, false)]
    [InlineData("after-right", false, true, true)]
    [InlineData("burst-07", false, true, true)]
    public void ReadsRealChargeAndInfinityFrames(string name, bool right, bool infinity, bool left)
    {
        if (Root() is not { } root) return;
        string path = Path.Combine(root, "build/snow-dual-20261213/185-snow-v4-084402/guanri-probe", name + ".png");
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root, "assets"), warmSnow: true);
        var hud = reader.ReadWarmSnowBattle(rgba);
        Assert.NotNull(hud);
        Assert.True(hud.Value.Guanri);
        Assert.Equal(right, hud.Value.SchoolReady);
        Assert.Equal(infinity, hud.Value.FreeFlight);
        Assert.Equal(left, hud.Value.FlightReady.HasValue);
    }

    [Theory]
    [InlineData("084957-0850-snow185-guanri-reapproach.png", (int)WarmSnowRunStage.StatueApproach)]
    [InlineData("085043-0850-snow185-v5-exit.png", (int)WarmSnowRunStage.BookSelect)]
    [InlineData("084318-0843-snow185-unlimited-near.png", (int)WarmSnowRunStage.Statue)]
    [InlineData("084323-0843-snow185-unlimited-choices.png", (int)WarmSnowRunStage.ChooseSchool)]
    [InlineData("084338-0843-snow185-guanri-confirm.png", (int)WarmSnowRunStage.SchoolSelected)]
    public void ReadsRealTempleNavigation(string name, int stage)
    {
        if (Root() is not { } root) return;
        string path = Path.Combine(root,"data/evidence/2026-12-13/daily-exploration",name);
        if (!File.Exists(path)) return;
        using var bgr = Cv2.ImRead(path);
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader = new GameScreenReader(Path.Combine(root, "assets"), warmSnow: true);
        var state = reader.ReadWarmSnowRun(rgba, 3, 3, false, explore:true);
        Assert.Equal(stage,(int)state.Stage);
        Assert.NotNull(state.Point);
    }
}
