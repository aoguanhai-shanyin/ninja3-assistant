using Xunit;

namespace Ninja3Worker;

public sealed class HouseTrainingCountdownTests
{
    [Theory]
    [InlineData("23小时00秒", 23 * 3600)]
    [InlineData("22小时59分", 23 * 3600 - 1)]
    [InlineData("01小时03分", 3780 + 59)]
    [InlineData("00小时40秒", 40)]
    [InlineData("01小时03分04秒", 3784)]
    [InlineData("03分04秒", 184)]
    [InlineData("00小时00秒", null)]
    [InlineData("167小时59分", 7 * 24 * 3600 - 1)]
    [InlineData("168小时00分", 7 * 24 * 3600)]
    [InlineData("168小时01秒", null)]
    public void HiddenSecondsNeverMoveTheDeadlineBeyondSevenDays(string timer, int? expected)
    {
        var words = timer.Select((c, i) => new OcrQueue.Word(c.ToString(), 40 + i * 32, 16, 30, 44)).ToArray();
        Assert.Equal(expected, HouseTraining.PositiveCountdown(words));
    }
}
