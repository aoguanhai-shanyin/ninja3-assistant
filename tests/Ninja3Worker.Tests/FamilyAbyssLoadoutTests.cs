using Xunit;
using static Ninja3Worker.FamilyAbyssCardVision;
using static Ninja3Worker.FamilyAbyssChallenge;

namespace Ninja3Worker;

public sealed class FamilyAbyssLoadoutTests
{
    // Five ordinary cards are already equipped. Compare candidates for the sixth slot.
    private static Card[] Six(Grade common, Grade fifth, Grade sixth, Kind special = Kind.Ordinary) =>
    [
        new(120, common, Kind.Ordinary, 1), new(329, common, Kind.Ordinary, 2),
        new(537, common, Kind.Ordinary, 3), new(745, common, Kind.Ordinary, 4),
        new(954, fifth, Kind.Ordinary, 5), new(1162, sixth, special, 6)
    ];

    [Fact]
    public void PreparationPrefersSixOrdinaryWhiteCards()
    {
        var goal = new Loadout(Mixed: false, Guard: false, Percent: false);
        var sixWhite = Fit(Six(Grade.White, Grade.White, Grade.White), goal);
        Assert.True(sixWhite.CompareTo(Fit(Six(Grade.White, Grade.White, Grade.Purple), goal)) > 0);
        Assert.True(sixWhite.CompareTo(Fit(Six(Grade.White, Grade.White, Grade.White, Kind.Wind), goal)) > 0);
    }

    [Fact]
    public void MixedLoadoutKeepsOneYellowAndReservesSpecialCardsUntilNeeded()
    {
        var goal = new Loadout(Mixed: true, Guard: false, Percent: false);
        var ordinary = Six(Grade.Purple, Grade.Purple, Grade.Yellow);
        var percent = Six(Grade.Purple, Grade.Purple, Grade.Yellow, Kind.Percent);
        var fivePurpleOneYellow = Fit(ordinary, goal);
        Assert.True(fivePurpleOneYellow.CompareTo(Fit(Six(Grade.Purple, Grade.Purple, Grade.Purple), goal)) > 0);
        Assert.True(fivePurpleOneYellow.CompareTo(Fit(Six(Grade.Purple, Grade.Yellow, Grade.Yellow), goal)) > 0);
        Assert.True(fivePurpleOneYellow.CompareTo(Fit(Six(Grade.Purple, Grade.Yellow, Grade.Purple, Kind.Shield), goal)) > 0);
        Assert.True(fivePurpleOneYellow.CompareTo(Fit(percent, goal)) > 0);
        var percentDue = goal with { Percent = true };
        Assert.True(Fit(percent, percentDue).CompareTo(Fit(ordinary, percentDue)) > 0);
    }

    [Fact]
    public void AfterAttemptLossPreferOnePurpleGuardThenOneWhiteWindBlade()
    {
        var goal = new Loadout(Mixed: true, Guard: true, Percent: false);
        var shield = Six(Grade.Purple, Grade.Yellow, Grade.Purple, Kind.Shield);
        var purpleWind = Six(Grade.Purple, Grade.Yellow, Grade.Purple, Kind.Wind);
        var whiteWind = Six(Grade.Purple, Grade.Yellow, Grade.White, Kind.Wind);
        var secondGuard = (Card[])shield.Clone();
        secondGuard[0] = secondGuard[0] with { Special = Kind.Wind };
        Assert.Equal(Fit(shield, goal), Fit(purpleWind, goal));
        Assert.True(Fit(shield, goal).CompareTo(Fit(secondGuard, goal)) > 0);
        Assert.True(Fit(shield, goal).CompareTo(Fit(whiteWind, goal)) > 0);
        Assert.True(Fit(whiteWind, goal).CompareTo(Fit(Six(Grade.Purple, Grade.Yellow, Grade.Purple), goal)) > 0);
    }

    [Fact]
    public void WhenTargetColourIsMissingOrdinaryWhiteBeatsAnEmptySlot()
    {
        var goal = new Loadout(Mixed: true, Guard: false, Percent: false);
        Assert.True(Fit(Six(Grade.Purple, Grade.Yellow, Grade.White), goal)
            .CompareTo(Fit(Six(Grade.Purple, Grade.Yellow, Grade.Empty), goal)) > 0);
    }
}
