using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowTalentFlowTests
{
    private static string Root()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj")))
            dir = dir.Parent ?? throw new DirectoryNotFoundException();
        return dir.FullName;
    }

    [Theory]
    [InlineData("1112-talent-bottom", false)]
    [InlineData("1113-talent-scroll-top", true)]
    public void CapturedTalentTreeHasEveryNodeInItsVisibleRows(string suffix, bool top)
    {
        using var img = Frame(suffix);
        if (img is null) return;
        var actual = WarmSnowTalentRanks.Read(img);
        for (int column = 0; column < 3; column++)
            Assert.Equal(WarmSnowTalentFlow.ExpectedCount(column, top),
                         WarmSnowTalentFlow.Visible(actual, column, top).Length);
    }

    [Fact]
    public void UpgradeNeedsLeftNodeAndVerifiedRedSoulPopupAndNeverRepeatsUnconfirmed()
    {
        using var grid = Frame("1112-talent-bottom");
        using var popup = Frame("1112-left-first-tooltip");
        using var zero = Frame("1052-cooldown-rank2");
        if (grid is null || popup is null || zero is null) return;
        using var reader = new GameScreenReader(Path.Combine(Root(), "assets"), warmSnow: true);
        var flow = new WarmSnowTalentFlow();

        reader.ReadWarmSnowDaily(grid);
        var select = flow.Next(reader, grid, _ => {});
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Tap, select.Kind);
        Assert.Equal(199, select.Point!.Value.X);
        Assert.InRange(select.Point.Value.Y, 185, 196);

        reader.ReadWarmSnowDaily(popup);
        var buy = flow.Next(reader, popup, _ => {});
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Tap, buy.Kind);
        Assert.InRange(buy.Point!.Value.X, 500, 525);
        Assert.InRange(buy.Point.Value.Y, 470, 490);

        reader.ReadWarmSnowDaily(grid);
        var dismiss = flow.Next(reader, grid, _ => throw new Exception("No upgrade confirmed"));
        Assert.Equal(883, dismiss.Point!.Value.X);
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Return, flow.Next(reader, grid, _ => {}).Kind);

        reader.ReadWarmSnowDaily(zero);
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Return, new WarmSnowTalentFlow().Next(reader, zero, _ => {}).Kind);
    }

    private static Mat? Frame(string suffix)
    {
        var folder = Path.Combine(Root(), "data/evidence/2026-12-13/daily-exploration");
        var file = Directory.Exists(folder) ? Directory.GetFiles(folder, $"*-{suffix}.png").FirstOrDefault() : null;
        if (file is null) return null;
        using var bgr = Cv2.ImRead(file);
        var rgba = new Mat();
        Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
        return rgba;
    }
}
