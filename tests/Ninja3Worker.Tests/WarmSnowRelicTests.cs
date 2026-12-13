using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowRelicTests
{
    private static string Root()
    {
        var p = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(p.FullName,"global.json")))
            p = p.Parent ?? throw new DirectoryNotFoundException();
        return p.FullName;
    }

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
    [InlineData("185045-snow-study-equip-yellowpaper.png", (int)WarmSnowRelicRank.Purple,(int)WarmSnowRelicRank.Blue)]
    [InlineData("185142-snow-study-third-equip.png",(int)WarmSnowRelicRank.Purple,(int)WarmSnowRelicRank.Purple)]
    public void ReadsTitleQualityRatherThanTheRelicArt(string name, int worn, int drop)
    {
        string path=Path.Combine(Root(),"data/evidence/2026-12-12/daily-exploration",name);
        if (!File.Exists(path)) return;
        using var image=Cv2.ImRead(path);
        using var rgba=image.CvtColor(ColorConversionCodes.BGR2RGBA);
        Assert.Equal(worn, (int)WarmSnowRelics.ReadRank(rgba,new(400,143,147,42)));
        Assert.Equal(drop, (int)WarmSnowRelics.ReadRank(rgba,new(820,143,147,42)));
        using var reader=new GameScreenReader(Path.Combine(Root(),"assets"),warmSnow:true);
        var choice=reader.ReadWarmSnowRun(rgba,3,3,false,explore:true);
        Assert.Equal(WarmSnowRunStage.EmptySlot,choice.Stage);
        Assert.Equal(new ScreenPoint(156,522),choice.Point);
    }

    [Theory]
    [InlineData("091410-0914-live-relic-follow.png",(int)WarmSnowRunStage.RelicLoot)]
    [InlineData("091428-0914-open-blue-heart.png",(int)WarmSnowRunStage.EmptySlot)]
    public void RecoversOccludedGroundIconAndBlueHeartPreview(string file, int wanted)
    {
        string path=Path.Combine(Root(),"data/evidence/2026-12-13/daily-exploration",file);
        if (!File.Exists(path)) return;
        using var image=Cv2.ImRead(path);
        using var rgba=image.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader=new GameScreenReader(Path.Combine(Root(),"assets"),warmSnow:true);
        var choice=reader.ReadWarmSnowRun(rgba,3,3,false,explore:true);
        Assert.Equal(wanted,(int)choice.Stage);
        Assert.NotNull(choice.Point);
    }

    [Theory]
    [InlineData("091650-0916-advance-after-npc.png",(int)WarmSnowRunStage.ChapterGuide)]
    [InlineData("094854-0948-185-current.png",(int)WarmSnowRunStage.ChapterGuide)]
    [InlineData("094927-0949-guide-open.png",(int)WarmSnowRunStage.ChapterGuide)]
    [InlineData("091709-0917-npc-conversation.png",(int)WarmSnowRunStage.ChapterConfirm)]
    public void ReadsConfirmedChapterAdvanceControls(string file, int wanted)
    {
        string path=Path.Combine(Root(),"data/evidence/2026-12-13/daily-exploration",file);
        if (!File.Exists(path)) return;
        using var image=Cv2.ImRead(path);
        using var rgba=image.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var reader=new GameScreenReader(Path.Combine(Root(),"assets"),warmSnow:true);
        var choice=reader.ReadWarmSnowRun(rgba,3,3,false,explore:true);
        Assert.Equal(wanted,(int)choice.Stage);
        Assert.NotNull(choice.Point);
    }

    [Theory]
    [InlineData("090956-0910-safe-room.png",true)]
    [InlineData("091015-0910-after-portal-pan.png",true)]
    [InlineData("091107-0911-blank-portal-open.png",false)]
    public void DetectsDarkUnlabelledPortalButNotItsFadeOrScenery(string path,bool want)
    {
        string file=Path.Combine(Root(),"data/evidence/2026-12-13/daily-exploration",path);
        if (!File.Exists(file)) return;
        using var image=Cv2.ImRead(file);
        using var rgba=image.CvtColor(ColorConversionCodes.BGR2RGBA);
        var found=WarmSnowUnlabelledPortal.Read(rgba);
        Assert.Equal(want, found.HasValue);
        if (found is { } p) Assert.InRange(p.X,1080,1246);
    }
}
