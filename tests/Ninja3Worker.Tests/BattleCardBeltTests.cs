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
        using var rgba = Belt("expanded");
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
        using var active = Belt("expanded");
        using var collapsed = Belt("collapsed");
        Assert.True(BattleCardBelt.AbyssExpanded(active));
        Assert.False(BattleCardBelt.AbyssExpanded(collapsed));
        Assert.NotNull(BattleCardBelt.ReadCharge(active, new(522, 568)));
        Assert.NotNull(BattleCardBelt.ReadCharge(active, new(746, 668)));
        Assert.Null(BattleCardBelt.ReadCharge(active, new(522, 668)));
    }

    private static Mat Belt(string state) => TestFrames.Read("AbyssCards", state, new Rect(486, 463, 360, 257));
}
