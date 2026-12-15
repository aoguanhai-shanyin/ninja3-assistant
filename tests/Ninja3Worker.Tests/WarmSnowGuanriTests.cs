using Xunit;

namespace Ninja3Worker;

public sealed class WarmSnowGuanriTests
{
    private static readonly ScreenPoint Left = new(310, 535), Right = new(970, 535);
    private static readonly WarmSnowBattleControls Ready = new(false, new(188, 629), new(1093, 623),
        Right, SchoolReady: true, FlightReady: Left);
    private static readonly WarmSnowBattleControls Cooling = Ready with { SchoolReady = false, SchoolCooling = true, FreeFlight = true };
    private static long At(int ms) => Qpc.Milliseconds(ms);

    [Fact]
    public void StartsLeftThenConfirmsRightAndKeepsBurstIndependentOfNinjutsu()
    {
        var skill = new WarmSnowGuanri();
        var flight = WarmSnowSchoolSkills.SlotId.Flight;
        var counter = WarmSnowSchoolSkills.SlotId.Counter;
        Assert.Equal(flight, skill.Observe(Ready, true, At(0), null)?.Slot);
        skill.Submitted(flight, At(0), Task.FromResult(true));
        Assert.Null(skill.Observe(Ready, true, At(179), null));
        Assert.Equal(counter, skill.Observe(Ready, true, At(180), null)?.Slot);
        skill.Submitted(counter, At(180), Task.FromResult(true));
        Assert.Null(skill.Observe(Ready, true, At(360), null));
        var log = new List<string>();
        Assert.Null(skill.Observe(Cooling, false, At(380), log.Add));
        Assert.Single(log);
        Assert.Equal(flight, skill.Observe(Cooling, true, At(480), null)?.Slot);
        skill.Submitted(flight, At(480), Task.FromResult(true));
        Assert.Null(skill.Observe(Cooling, true, At(739), null));
        Assert.Equal(flight, skill.Observe(Cooling, true, At(740), null)?.Slot);
        skill.Submitted(flight, At(5000), Task.FromResult(true));
        Assert.Null(skill.Observe(Cooling, true, At(5300), null));
        Assert.Null(skill.Observe(Cooling with { FlightReady = null }, true, At(5600), null));
        Assert.Equal(flight, skill.Observe(Ready, true, At(29000), null)?.Slot);
    }

    [Fact]
    public void FlightOnlyStillFiresAgainWhenRightIsReady()
    {
        var skill = new WarmSnowGuanri();
        var flight = WarmSnowSchoolSkills.SlotId.Flight;
        Assert.Equal(flight, skill.Observe(Ready, true, At(0), null, allowCounter: false)?.Slot);
        skill.Submitted(flight, At(0), Task.FromResult(true));
        Assert.Null(skill.Observe(Ready, true, At(210), null, allowCounter: false));
        Assert.Equal(flight, skill.Observe(Ready, true, At(420), null, allowCounter: false)?.Slot);
        Assert.Equal(WarmSnowSchoolSkills.SlotId.Counter, skill.Observe(Ready, true, At(500), null)?.Slot);
    }

    [Fact]
    public void FailedOrEmptyFlightCannotSpendRightFirst()
    {
        var skill = new WarmSnowGuanri();
        Assert.Null(skill.Observe(Ready with { FlightReady = null }, true, At(0), null));
        skill.Submitted(WarmSnowSchoolSkills.SlotId.Flight, At(100), Task.FromResult(false));
        Assert.Null(skill.Observe(Ready, true, At(350), null));
        Assert.Equal(Left, skill.Observe(Ready, true, At(550), null)?.Point);
    }
}
