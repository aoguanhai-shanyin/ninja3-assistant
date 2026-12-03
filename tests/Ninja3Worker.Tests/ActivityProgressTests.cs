using Xunit;

namespace Ninja3Worker;

public sealed class ActivityProgressTests
{
    [Fact]
    public Task FamilyAbyssScheduleAndProgressSurviveRestart() => FamilyAbyssScheduleReplay.Verify();

    [Fact]
    public Task RegionalBossCountsOnlyDistinctWinsAcrossRestart() => RegionalBossProgressReplay.Verify([]);
}
