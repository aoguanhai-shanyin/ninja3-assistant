using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowTalentFlowTests
{
    [Theory]
    [InlineData("talent-bottom", false)]
    [InlineData("talent-top", true)]
    public void CapturedTalentTreeHasEveryNodeInItsVisibleRows(string name, bool top)
    {
        using var img = WarmSnowFrames.Read(name);
        var actual = WarmSnowTalentRanks.Read(img);
        for (int column = 0; column < 3; column++)
            Assert.Equal(WarmSnowTalentFlow.ExpectedCount(column, top),
                         WarmSnowTalentFlow.Visible(actual, column, top).Length);
    }

    [Fact]
    public void UpgradeNeedsLeftNodeAndVerifiedRedSoulPopupAndNeverRepeatsUnconfirmed()
    {
        using var grid = WarmSnowFrames.Read("talent-bottom");
        using var popup = WarmSnowFrames.Read("talent-popup");
        using var zero = WarmSnowFrames.Read("talent-empty-wallet");
        using var reader = WarmSnowFrames.CreateReader(Calibrate);
        var flow = new WarmSnowTalentFlow();

        Assert.Equal(WarmSnowPanel.Talents, reader.ReadWarmSnowDaily(grid).Panel);
        var select = flow.Next(reader, grid, _ => {});
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Tap, select.Kind);
        Assert.Equal(199, select.Point!.Value.X);
        Assert.InRange(select.Point.Value.Y, 185, 196);

        Assert.Equal(WarmSnowTalentFlow.DismissPoint, reader.ReadWarmSnowDaily(popup).Close);
        var buy = flow.Next(reader, popup, _ => {});
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Tap, buy.Kind);
        Assert.InRange(buy.Point!.Value.X, 500, 525);
        Assert.InRange(buy.Point.Value.Y, 470, 490);

        reader.ReadWarmSnowDaily(grid);
        var dismiss = flow.Next(reader, grid, _ => throw new Exception("No upgrade confirmed"));
        Assert.Equal(883, dismiss.Point!.Value.X);
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Return, flow.Next(reader, grid, _ => {}).Kind);

        Assert.Equal(WarmSnowPanel.Talents, reader.ReadWarmSnowDaily(zero).Panel);
        Assert.Equal(WarmSnowTalentFlow.ActionKind.Return, new WarmSnowTalentFlow().Next(reader, zero, _ => {}).Kind);
    }

    private static void Calibrate(string directory)
    {
        // The bottom view, target popup and post-purchase wallet each have
        // independent references. The earlier popup even opens on another node.
        using var top = WarmSnowFrames.Read("talent-top");
        using var preview = WarmSnowFrames.Read("talent-prior-preview");
        using var check = WarmSnowFrames.Read("talent-later-check");
        WarmSnowFrames.SaveTemplate(directory, "talent-life", top, new(130, 513, 142, 101));
        WarmSnowFrames.SaveTemplate(directory, "talent-wallet", top, new(1060, 17, 51, 48));
        WarmSnowFrames.SaveTemplate(directory, "talent-return", top, new(693, 652, 188, 34));
        WarmSnowFrames.SaveTemplate(directory, "talent-upgrade", preview, new(389, 591, 85, 31));
        WarmSnowFrames.SaveTemplate(directory, "talent-cost-soul", preview, new(401, 540, 29, 32));
        WarmSnowFrames.SaveTemplate(directory, "talent-zero", check, new(1151, 32, 23, 24));
    }
}
