using static Ninja3Worker.WarmSnowFrames;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowGuanriFrameTests
{
    private const string Book = "book-select";
    private const string Choices = "school-choices";
    private const string Selected = "school-confirmed";

    [Theory]
    [InlineData("preleft", true, false, true)]
    [InlineData("after-left", true, false, false)]
    [InlineData("after-right", false, true, true)]
    [InlineData("burst-07", false, true, true)]
    public void ReadsRealChargeAndInfinityFrames(string name, bool right, bool infinity, bool left)
    {
        using var rgba = Read(name);
        using var reader = CreateReader(directory =>
        {
            // Never use the frame under test as its own button reference.
            using var charged = Read(name == "preleft" ? "after-left" : "preleft");
            using var burst = Read(name == "after-right" ? "burst-07" : "after-right");
            SaveTemplate(directory, "motion-down", charged, new(155, 595, 67, 68));
            SaveTemplate(directory, "motion-jump", charged, new(1057, 583, 73, 80));
            SaveTemplate(directory, "guanri-flight", charged, new(286, 500, 46, 21));
            SaveTemplate(directory, "wuxiang-ready", charged, new(941, 504, 57, 57));
            SaveTemplate(directory, "guanri-infinity", burst, new(291, 524, 32, 24));
        });
        var hud = reader.ReadWarmSnowBattle(rgba);
        Assert.NotNull(hud);
        Assert.True(hud.Value.Guanri);
        Assert.Equal(right, hud.Value.SchoolReady);
        Assert.Equal(infinity, hud.Value.FreeFlight);
        Assert.Equal(left, hud.Value.FlightReady.HasValue);
    }

    [Theory]
    [InlineData("temple-approach", (int)WarmSnowRunStage.StatueApproach)]
    [InlineData(Book, (int)WarmSnowRunStage.BookSelect)]
    [InlineData("temple-statue", (int)WarmSnowRunStage.Statue)]
    [InlineData(Choices, (int)WarmSnowRunStage.ChooseSchool)]
    [InlineData(Selected, (int)WarmSnowRunStage.SchoolSelected)]
    public void ReadsRealTempleNavigation(string name, int stage)
    {
        using var rgba = Read(name);
        using var reader = CreateReader(directory =>
        {
            using var far = Read("temple-align");
            using var near = Read("temple-close");
            using var school = Read("school-open");
            using var panel = Read(name == Selected ? Choices : Selected);
            using var enabled = Read("book-selected");
            using var book = Read(Book);
            SaveTemplate(directory, "temple", far, new(158, 77, 175, 30));
            SaveTemplate(directory, "statue-unlimited-figure", far, new(213, 90, 117, 90));
            SaveTemplate(directory, "statue-unlimited", near, new(315, 180, 157, 66));
            SaveTemplate(directory, "school-unlimited-title", panel, new(56, 225, 31, 133));
            SaveTemplate(directory, "school-close", panel, new(1115, 126, 51, 51));
            SaveTemplate(directory, "school-guanri", school, new(742, 436, 72, 82));
            SaveTemplate(directory, "school-select", school, new(852, 540, 141, 33));
            SaveTemplate(directory, "book-title", enabled, new(576, 70, 133, 35));
            SaveTemplate(directory, "book-confirm-enabled", enabled, new(691, 664, 162, 26));
            // Only this offer contains the rage card. The page and button state
            // above are independently matched before the card can be selected.
            SaveTemplate(directory, "book-rage", book, new(274, 371, 77, 31));
        });
        var state = reader.ReadWarmSnowRun(rgba, 3, 3, false, explore: true);
        Assert.Equal(stage, (int)state.Stage);
        Assert.NotNull(state.Point);
    }
}
