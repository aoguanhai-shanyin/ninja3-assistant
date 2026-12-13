using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FamilyAbyssFridayRoomTests
{
    [LocalAbyssReplay]
    [InlineData("family-abyss-scroll-join")]
    [InlineData("family-abyss-scroll-refresh")]
    [InlineData("family-abyss-scroll-return")]
    [InlineData("family-abyss-scroll-middle")]
    [InlineData("family-abyss-scroll-middle-return")]
    [InlineData("family-abyss-card-friday-room")]
    [InlineData("family-abyss-card-covered-room")]
    [InlineData("family-abyss-kicked-rejoin")]
    [InlineData("family-abyss-team-timeout")]
    [InlineData("family-abyss-kicked-only-team")]
    [InlineData("family-abyss-quiet-room")]
    [InlineData("family-abyss-preparation")]
    [InlineData("family-abyss-card-prestart")]
    [InlineData("family-abyss-card-attempt-drop")]
    [InlineData("family-abyss-card-slow-frames")]
    [InlineData("family-abyss-card-stock-exhausted")]
    public Task FridayRoomInputsMatchRecording(string scenario) =>
        ActivitySettlementReplay.Verify(scenario, Repository!, Path.Combine(Repository!, "assets"));

    [Fact]
    public void QuietRoomFingerprintIgnoresCountdownButNotRoomChanges()
    {
        using var frame = new Mat(new Size(1280, 720), MatType.CV_8UC4, Scalar.All(42));
        ulong before = FamilyAbyssChallenge.RoomWaitSignature(frame, ignoreCountdown: true);
        using (var countdown = frame.SubMat(new Rect(1010, 649, 220, 22)))
            countdown.SetTo(Scalar.All(150));
        Assert.Equal(before, FamilyAbyssChallenge.RoomWaitSignature(frame, ignoreCountdown: true));
        using (var ready = frame.SubMat(new Rect(970, 650, 260, 30)))
            ready.SetTo(Scalar.All(151));
        Assert.NotEqual(before, FamilyAbyssChallenge.RoomWaitSignature(frame));
        using var notice = frame.SubMat(new Rect(430, 270, 420, 170));
        notice.SetTo(Scalar.All(240));
        ulong withNotice = FamilyAbyssChallenge.RoomWaitSignature(frame);
        notice.SetTo(Scalar.All(42));
        Assert.NotEqual(withNotice, FamilyAbyssChallenge.RoomWaitSignature(frame));
    }

    [LocalGuardRelay]
    public Task VisibleGuardCardIsOnlyTappedOnceAfterRelay() =>
        FamilyAbyssBattleReplay.Verify(Repository!, Path.Combine(Repository!, "assets"), guardOnly: true);

    private static string? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker", "Ninja3Worker.csproj")))
                    return dir.FullName;
            return null;
        }
    }

    private sealed class LocalGuardRelayAttribute : FactAttribute
    {
        public LocalGuardRelayAttribute()
        {
            var repository = Repository;
            string[] frames = [FamilyAbyssBattleReplay.EquippedCards, FamilyAbyssBattleReplay.BossWithCards,
                FamilyAbyssBattleReplay.FirstRelay];
            if (repository is null || frames.Any(frame => !File.Exists(Path.Combine(repository, frame))))
                Skip = "需要本地 152 装配、Boss 和接力实机截图。";
        }
    }

    private sealed class LocalAbyssReplayAttribute : TheoryAttribute
    {
        public LocalAbyssReplayAttribute()
        {
            var repository = Repository;
            if (repository is null ||
                !Directory.Exists(Path.Combine(repository, "tests/fixtures/evidence/2026-11-27/daily-exploration")) &&
                !Directory.Exists(Path.Combine(repository, "tests/fixtures/evidence/2026-12-02/185-family-cards")))
                Skip = "需要本地 152 与 185 深渊实机回放素材。";
        }
    }
}
