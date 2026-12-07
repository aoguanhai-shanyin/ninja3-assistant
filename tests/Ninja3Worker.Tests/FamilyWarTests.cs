using Xunit;

namespace Ninja3Worker;

public sealed class FamilyWarTests
{
    [Fact]
    public void HeadRewardsMustStayClearBeforeCompletion()
    {
        long clearAt = 0, now = Qpc.Now;
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(false, now, ref clearAt));
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(true, now, ref clearAt));
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(false, now + Qpc.Milliseconds(600), ref clearAt));
        long confirmed = now + Qpc.Milliseconds(1_200);
        Assert.False(FamilyWarActivity.ConfirmHeadRewards(true, confirmed, ref clearAt));
        Assert.True(FamilyWarActivity.ConfirmHeadRewards(true, confirmed + Qpc.Milliseconds(1_200), ref clearAt));
    }
}
