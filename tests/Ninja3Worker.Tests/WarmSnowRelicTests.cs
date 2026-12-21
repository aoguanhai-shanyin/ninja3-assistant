using OpenCvSharp;
using static Ninja3Worker.WarmSnowFrames;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowRelicTests
{
    private const string YellowPaper = "relic-yellow-paper";
    private const string ThirdSlot = "relic-third-slot";
    private const string BlueHeart = "relic-blue-heart";
    private const string Occluded = "relic-occluded";
    private const string Guide = "relic-guide";
    private const string Edge = "relic-guide-edge";
    private const string Confirm = "relic-chapter-confirm";
    private static readonly Rect ChapterTitle = new(552, 232, 165, 39);
    private static readonly Rect EnterChapter = new(550, 445, 180, 41);

    private static GameScreenReader GearReader(string name) => CreateReader(directory =>
    {
        using var pick = Read("relic-pick-reference");
        using var replace = Read(name == YellowPaper ? ThirdSlot : YellowPaper);
        SaveTemplate(directory, "gear-menu", pick, new(22, 13, 72, 60));
        SaveTemplate(directory, "gear-close", pick, new(1138, 79, 54, 58));
        SaveTemplate(directory, "gear-empty", pick, new(126, 483, 55, 63));
        SaveTemplate(directory, "gear-current-empty", pick, new(433, 147, 86, 32));
        SaveTemplate(directory, "gear-pick", pick, new(1108, 504, 90, 87));
        SaveTemplate(directory, "gear-replace", replace, new(1111, 505, 84, 80));
    });

    private static GameScreenReader RoomReader(string name) => CreateReader(directory =>
    {
        // An unobstructed drop supplies both icon sizes, with the room clock and menu.
        using var ground = Read("relic-ground-reference");
        SaveTemplate(directory, "room-time", ground, new(119, 81, 130, 23));
        SaveTemplate(directory, "room-menu", ground, new(1190, 24, 68, 56));
        SaveTemplate(directory, "loot-relic", ground, new(502, 448, 68, 74));
        SaveTemplate(directory, "loot-relic-right", ground, new(547, 457, 22, 50));

        // Cross-check different NPC poses so partial matches require the nearby dialogue.
        using var guide = Read(name == Guide ? Edge : Guide);
        SaveTemplate(directory, "chapter-guide", guide, new(name == Guide ? 1080 : 854, 403, 76, 68));
        SaveTemplate(directory, "chapter-guide-dialog", guide, new(name == Guide ? 1119 : 894, 229, 126, 130));

        // Only one capture shows the confirmation. Independently remove each
        // anchor below to check that neither alone can trigger the action.
        using var confirm = Read(Confirm);
        SaveTemplate(directory, "chapter-title", confirm, ChapterTitle);
        SaveTemplate(directory, "chapter-enter", confirm, EnterChapter);
    });

    [Fact]
    public void FillsEmptySlotsThenOnlyStrictlyUpgradesTheWeakestKnownSlot()
    {
        WarmSnowRelicRank W = WarmSnowRelicRank.White, B = WarmSnowRelicRank.Blue,
            P = WarmSnowRelicRank.Purple, G = WarmSnowRelicRank.Gold, E = WarmSnowRelicRank.Empty;
        Assert.Equal(3, WarmSnowRelics.Choose(W, [E,E,E,E]));
        Assert.Equal(0, WarmSnowRelics.Choose(W, [E,P,B,G]));
        Assert.Equal(2, WarmSnowRelics.Choose(G, [B,G,W,P]));
        Assert.Null(WarmSnowRelics.Choose(P, [P,G,P,G]));
        Assert.Null(WarmSnowRelics.Choose(W, [P,G,P,G]));
        Assert.Null(WarmSnowRelics.Choose(WarmSnowRelicRank.Unknown, [E,E,E,E]));
    }

    [Theory]
    [InlineData(YellowPaper, (int)WarmSnowRelicRank.Purple, (int)WarmSnowRelicRank.Blue)]
    [InlineData(ThirdSlot, (int)WarmSnowRelicRank.Purple, (int)WarmSnowRelicRank.Purple)]
    public void ReadsTitleQualityRatherThanTheRelicArt(string name, int worn, int drop)
    {
        using var rgba = Read(name);
        Assert.Equal(worn, (int)WarmSnowRelics.ReadRank(rgba, new(400, 143, 147, 42)));
        Assert.Equal(drop, (int)WarmSnowRelics.ReadRank(rgba, new(820, 143, 147, 42)));
        using var reader = GearReader(name);
        var choice = reader.ReadWarmSnowRun(rgba, 3, 3, false, explore: true);
        Assert.Equal(WarmSnowRunStage.EmptySlot, choice.Stage);
        Assert.Equal(new ScreenPoint(156, 522), choice.Point);
    }

    [Theory]
    [InlineData(Occluded, (int)WarmSnowRunStage.RelicLoot, 502, 574)]
    [InlineData(BlueHeart, (int)WarmSnowRunStage.EmptySlot, 156, 522)]
    public void RecoversOccludedGroundIconAndBlueHeartPreview(string name, int wanted, int x, int y)
    {
        using var rgba = Read(name);
        using var reader = name == BlueHeart ? GearReader(name) : RoomReader(name);
        var choice = reader.ReadWarmSnowRun(rgba, 3, 3, false, explore: true);
        Assert.Equal(wanted, (int)choice.Stage);
        Assert.NotNull(choice.Point);
        Assert.Equal(new ScreenPoint(x, y), choice.Point);
    }

    [Fact]
    public void DailyRelicAcceptsADifferentPortraitAndStillRequiresAnEmptySecondarySlot()
    {
        using var reader = GearReader(BlueHeart);
        using var image = Read(BlueHeart);
        var first = reader.ReadWarmSnowRun(image, 1, 0, false);
        Assert.Null(reader.Match("warm-snow/gear-menu"));
        Assert.NotNull(reader.Match("warm-snow/gear-menu", threshold: .86));
        Assert.Equal(WarmSnowRunStage.EmptySlot, first.Stage);
        Assert.Equal(new ScreenPoint(156, 522), first.Point);

        using var last = image.SubMat(new Rect(110, 478, 95, 90));
        last.SetTo(Scalar.Black);
        var next = reader.ReadWarmSnowRun(image, 1, 0, false);
        Assert.Equal(WarmSnowRunStage.EmptySlot, next.Stage);
        Assert.Equal(new ScreenPoint(156, 406), next.Point);
        Assert.Equal(WarmSnowRunStage.Gear, reader.ReadWarmSnowRun(image, 3, 0, true).Stage);

        // Keep this portrait and use an independently captured occupied core.
        using var replacement = Read(ThirdSlot);
        var menu = new Rect(10, 2, 100, 94);
        using var source = image.SubMat(menu);
        using var target = replacement.SubMat(menu);
        source.CopyTo(target);
        var worn = reader.ReadWarmSnowRun(replacement, 1, 0, false);
        Assert.Equal(WarmSnowRunStage.Gear, worn.Stage);
        Assert.Equal(new ScreenPoint(1165, 108), worn.Point);

        using var button = replacement.SubMat(new Rect(1089, 484, 127, 122));
        button.SetTo(Scalar.Black);
        Assert.Equal(WarmSnowRunStage.Unknown, reader.ReadWarmSnowRun(replacement, 1, 0, false).Stage);
        using var close = image.SubMat(new Rect(1118, 63, 95, 95));
        close.SetTo(Scalar.Black);
        Assert.Equal(WarmSnowRunStage.Unknown, reader.ReadWarmSnowRun(image, 1, 0, false).Stage);
    }

    [Fact]
    public void RejectsOccludedGroundIconWithoutTheRelicGlow()
    {
        using var rgba = Read(Occluded);
        using var reader = RoomReader(Occluded);
        using var glow = rgba.SubMat(new Rect(462, 540, 80, 57));
        glow.SetTo(new Scalar(0, 0, 0, 255));
        var choice = reader.ReadWarmSnowRun(rgba, 3, 3, false, explore: true);
        Assert.Null(reader.Match("warm-snow/loot-relic"));
        Assert.NotNull(reader.Match("warm-snow/loot-relic-right"));
        Assert.NotEqual(WarmSnowRunStage.RelicLoot, choice.Stage);
    }

    [Theory]
    [InlineData(Guide, (int)WarmSnowRunStage.ChapterGuide)]
    [InlineData(Edge, (int)WarmSnowRunStage.ChapterGuide)]
    [InlineData("relic-guide-open", (int)WarmSnowRunStage.ChapterGuide)]
    [InlineData(Confirm, (int)WarmSnowRunStage.ChapterConfirm)]
    public void ReadsConfirmedChapterAdvanceControls(string name, int wanted)
    {
        using var rgba = Read(name);
        using var reader = RoomReader(name);
        var choice = reader.ReadWarmSnowRun(rgba, 3, 3, false, explore: true);
        Assert.Equal(wanted, (int)choice.Stage);
        Assert.NotNull(choice.Point);
    }

    [Theory]
    [InlineData(Guide)]
    [InlineData(Edge)]
    public void AResumedDailyOnlyAdvancesPastTheGuideAfterReadingTheTasks(string name)
    {
        using var rgba = Read(name);
        using var reader = RoomReader(name);
        var room = reader.ReadWarmSnowRun(rgba, 1, 1, false);
        Assert.Equal(WarmSnowRunStage.SafeRoom, room.Stage);
        Assert.Equal(room, WarmSnowSafeRoom.Resolve(reader, rgba, room, explore: false));
        var guide = WarmSnowSafeRoom.Resolve(reader, rgba, room, explore: false, pendingDaily: true);
        Assert.Equal(WarmSnowRunStage.ChapterGuide, guide.Stage);
        Assert.NotNull(guide.Point);
        Assert.Equal(room.Exit, guide.Exit);
        Assert.Equal(guide, WarmSnowSafeRoom.Resolve(reader, rgba, guide, explore: false, pendingDaily: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequiresBothChapterTitleAndEnterButton(bool hideTitle)
    {
        using var rgba = Read(Confirm);
        using var reader = RoomReader(Confirm);
        using var hidden = rgba.SubMat(hideTitle ? ChapterTitle : EnterChapter);
        hidden.SetTo(new Scalar(0, 0, 0, 255));
        var choice = reader.ReadWarmSnowRun(rgba, 3, 3, false, explore: true);
        Assert.NotNull(reader.Match(hideTitle ? "warm-snow/chapter-enter" : "warm-snow/chapter-title"));
        Assert.NotEqual(WarmSnowRunStage.ChapterConfirm, choice.Stage);
    }

    [Theory]
    [InlineData("relic-portal-edge", true)]
    [InlineData("relic-portal-pan", true)]
    [InlineData("relic-portal-fade", false)]
    public void DetectsDarkUnlabelledPortalButNotItsFadeOrScenery(string name, bool want)
    {
        using var rgba = Read(name);
        var found = WarmSnowUnlabelledPortal.Read(rgba);
        Assert.Equal(want, found.HasValue);
        if (found is { } p) Assert.InRange(p.X, 1080, 1246);
    }
}
