using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BattleCardBeltTests
{
    [Fact]
    public async Task KnownEquippedGuardStillCastsAfterTheConfirmedFamilyAbyssRelay()
    {
        string? repository = Environment.GetEnvironmentVariable("NINJA3_REPO");
        if (string.IsNullOrEmpty(repository)) return;
        string assets = Path.Combine(repository, "dist", "Ninja3Assistant", "worker", "assets");
        await FamilyAbyssBattleReplay.Verify(repository, assets, guardOnly: true);
    }

    [Fact]
    public async Task ReadyCardIsPressedOnlyOnceForTheSameChargeBadge()
    {
        string? repository = Environment.GetEnvironmentVariable("NINJA3_REPO");
        if (string.IsNullOrEmpty(repository)) return;
        string path = Path.Combine(repository, "tests", "fixtures", "evidence", "2026-11-27",
            "family-abyss-152", "boss-cards.png");
        using var bgr = Cv2.ImRead(path);
        Assert.False(bgr.Empty());
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized.WaitAsync(TimeSpan.FromSeconds(3));
        var cards = new DungeonChargeCards();
        Assert.False(Observe(1));
        await Task.Delay(105);
        Assert.True(Observe(2));
        await Task.Delay(205);
        Observe(3);
        await Task.Delay(105);
        Assert.Single(device.Presses, point => point.X == 522 && point.Y == 568);

        bool Observe(long sequence)
        {
            Assert.True(touch.TryStamp(sequence, out var stamp));
            return cards.TryCast(new(stamp, GameScene.Battle), rgba, touch);
        }
    }

    [Fact]
    public void RecognizesARealExpandedAbyssBeltWithoutMistakingWeaponsOrSpentCards()
    {
        string? repository = Environment.GetEnvironmentVariable("NINJA3_REPO");
        if (string.IsNullOrEmpty(repository)) return;
        var fixture = Path.Combine(repository, "tests", "fixtures", "evidence", "2026-11-27", "family-abyss-152");
        using var active = Load("boss-cards.png");
        using var collapsed = Load("boss-spent-cards.png");
        Assert.True(BattleCardBelt.AbyssExpanded(active));
        Assert.False(BattleCardBelt.AbyssExpanded(collapsed));
        Assert.NotNull(BattleCardBelt.ReadCharge(active, new(522, 568)));
        Assert.NotNull(BattleCardBelt.ReadCharge(active, new(746, 668)));
        Assert.Null(BattleCardBelt.ReadCharge(active, new(522, 668)));

        Mat Load(string name)
        {
            using var bgr = Cv2.ImRead(Path.Combine(fixture, name));
            Assert.False(bgr.Empty());
            return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        }
    }
}
