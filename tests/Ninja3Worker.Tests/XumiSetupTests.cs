using Xunit;

namespace Ninja3Worker;

public sealed class XumiSetupTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThirdDifficultyRequiresBothTeamsAndWeapon(bool daqian)
    {
        var trial = daqian ? XumiTrial.Daqian : XumiTrial.Fangcun;
        var point = new ScreenPoint(1090, 637);
        var screen = new XumiScreen(default, XumiPhase.Setup, Action: point, Trial: trial,
            First: XumiLead.Filled, Second: XumiLead.Filled, Difficulty: 3);
        Assert.Equal(point, screen.StartPoint(trial));
        Assert.Null((screen with { First = XumiLead.Unknown }).StartPoint(trial));
        Assert.Null((screen with { Second = XumiLead.Empty }).StartPoint(trial));
        Assert.Null((screen with { MissingWeapon = true }).StartPoint(trial));
        Assert.Null((screen with { Difficulty = null }).StartPoint(trial));
    }
}
