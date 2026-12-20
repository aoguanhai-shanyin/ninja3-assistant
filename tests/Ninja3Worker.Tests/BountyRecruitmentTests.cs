using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BountyRecruitmentTests
{
    [Fact]
    public void SoloRoomRequiresBothGuestCardsToBeVisiblyEmpty()
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Assert.False(BountyRosterPage.RoomLooksSolo(frame));
        foreach (int x in new[] { 535, 785 })
            Cv2.Rectangle(frame, new Rect(x, 165, 16, 45), new Scalar(90, 72, 41, 255), -1);
        Assert.True(BountyRosterPage.RoomLooksSolo(frame));
        Cv2.Rectangle(frame, new Rect(785, 166, 8, 32), Scalar.White, -1);
        Assert.False(BountyRosterPage.RoomLooksSolo(frame));
        Assert.False(BountyRosterPage.RoomLooksFull(frame));
    }

    [Theory]
    [InlineData("地区频道")]
    [InlineData("杭州市")]
    public void RegionRecruitmentSendsOnceAfterTheChannelIsConfirmed(string region)
    {
        var recruitment = new RegionRecruitment();
        List<ScreenPoint> taps = [];
        List<string> messages = [];
        long now = Qpc.Now;
        int closes = 0;
        Assert.True(recruitment.Begin(now, Tap, new(1196, 59)));
        Feed("组队频道", 1);
        Feed(region, 2);
        Feed(region, 3);
        Feed(region, 4, "58秒后可以再次发送消息");
        Assert.Equal([new(1196, 59), new(1212, 440), new(1045, 601)], taps);
        Assert.Equal(["地区频道招募已发送。"], messages);
        Assert.True(recruitment.Sent);
        Assert.Equal(1, closes);
        recruitment.Reset();
        Assert.False(recruitment.Available(now + Qpc.Milliseconds(5000)));

        void Feed(string channel, int seconds, string? notice = null) =>
            Present(recruitment, now, channel, seconds, Tap, () => { closes++; return true; }, messages.Add, notice);
        bool Tap(ScreenPoint point) { taps.Add(point); return true; }
    }

    [Fact]
    public void CyclingNonRegionalChannelsDoesNotSendRecruitment()
    {
        var recruitment = new RegionRecruitment();
        List<ScreenPoint> taps = [];
        int closes = 0;
        long now = Qpc.Now;
        Assert.True(recruitment.Begin(now, Tap, new(1196, 59)));
        string[] channels = ["组队频道", "竞赛频道", "家族频道", "组队频道"];
        for (int i = 0; i < channels.Length; i++)
            Present(recruitment, now, channels[i], i + 1, Tap, () => { closes++; return true; }, _ => { });
        Assert.Equal([new(1196, 59), new(1212, 440), new(1212, 440), new(1212, 440)], taps);
        Assert.True(recruitment.Finished);
        Assert.False(recruitment.Sent);
        Assert.Equal(1, closes);

        bool Tap(ScreenPoint point) { taps.Add(point); return true; }
    }

    [Fact]
    public void OwnedOrdersExhaustFriendsThenClanBeforeUsingTeamChannel()
    {
        Assert.Equal(BountyRecruitTab.Friends, RoomRecruitmentOrder.NextSource(BountySocialGoal.Both, BountySocialGoal.None));
        Assert.Equal(BountyRecruitTab.Family, RoomRecruitmentOrder.NextSource(BountySocialGoal.Both, BountySocialGoal.Friend));
        Assert.Equal(BountyRecruitTab.Friends, RoomRecruitmentOrder.NextSource(BountySocialGoal.Both, BountySocialGoal.Family));
        Assert.Null(RoomRecruitmentOrder.NextSource(BountySocialGoal.Both, BountySocialGoal.Both));
        Assert.False(RoomRecruitmentOrder.MayPostOwnedOrder(BountySocialGoal.None, canDepart: false, hasVacancy: true));
        Assert.False(RoomRecruitmentOrder.MayPostOwnedOrder(BountySocialGoal.Friend, canDepart: false, hasVacancy: true));
        Assert.False(RoomRecruitmentOrder.MayPostOwnedOrder(BountySocialGoal.Both, canDepart: true, hasVacancy: true));
        Assert.False(RoomRecruitmentOrder.MayPostOwnedOrder(BountySocialGoal.Both, canDepart: false, hasVacancy: false));
        Assert.True(RoomRecruitmentOrder.MayPostOwnedOrder(BountySocialGoal.Both, canDepart: false, hasVacancy: true));
    }

    [Theory]
    [InlineData(350, 603)]
    [InlineData(603, 856)]
    [InlineData(856, 1109)]
    [InlineData(1109, 350)]
    public void OwnedOrderDepartureRequiresTwoDistinctReadyGuestsAndEnabledStart(int first, int second)
    {
        using var room = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        var green = new Scalar(161, 225, 76, 255);
        Cv2.Rectangle(room, new Rect(85, 557, 108, 25), new Scalar(44, 189, 239, 255), -1);
        Cv2.Rectangle(room, new Rect(first, 568, 76, 5), green, -1);
        Assert.False(BountyTeamRoomPage.HasReadyOrderParty(room));
        Cv2.Rectangle(room, new Rect(second, 568, 76, 5), green, -1);
        Assert.True(BountyTeamRoomPage.HasReadyOrderParty(room));
        Assert.Null(BountyTeamRoomPage.FindCaptainDeparture(room, ownedOrder: true));
        Cv2.Rectangle(room, new Rect(985, 640, 240, 46), green, -1);
        Assert.Equal(new ScreenPoint(1110, 663), BountyTeamRoomPage.FindCaptainDeparture(room, ownedOrder: true));
        Assert.Equal(first == 350 && second == 603, BountyTeamRoomPage.HasReadyOrderParty(room, rosterOpen: true));
        Cv2.Rectangle(room, new Rect(first, 568, 76, 5), Scalar.Black, -1);
        Assert.Null(BountyTeamRoomPage.FindCaptainDeparture(room, ownedOrder: true));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TeamRecruitmentOnlyConfirmsCooldownFollowingItsOwnSend(bool coolingDown)
    {
        var recruitment = new RegionRecruitment(teamChannel: true);
        var taps = new List<ScreenPoint>();
        var messages = new List<string>();
        long now = Qpc.Now;
        Assert.True(recruitment.BeginVisible(now));
        void Feed(int seconds, string? notice = null) => Present(recruitment, now, "组队频道", seconds,
            point => { taps.Add(point); return true; }, () => true, messages.Add, notice);
        if (!coolingDown)
        {
            Feed(1);
            Feed(2);
            Assert.False(recruitment.Sent);
            Assert.Empty(messages);
        }
        Feed(3, "58秒后可以再次发送消息");
        Assert.True(recruitment.Finished);
        Assert.Equal(!coolingDown, recruitment.Sent);
        if (coolingDown) Assert.Empty(taps);
        else Assert.Equal(new ScreenPoint(1045, 601), Assert.Single(taps));
        Assert.Equal(coolingDown ? "招募发送仍在冷却。" : "悬赏组队频道招募已发送。", Assert.Single(messages));
    }

    [Fact]
    public void KnownChatDrawerDoesNotClickTheTabAgain()
    {
        var recruitment = new RegionRecruitment();
        var now = Qpc.Now;
        Assert.True(recruitment.BeginVisible(now));
        Assert.False(recruitment.BeginVisible(now));
        var taps = new List<ScreenPoint>();
        Present(recruitment, now, "地区频道", 1, at => { taps.Add(at); return true; }, () => true, _ => { });
        Assert.Equal(new ScreenPoint(1045, 601), Assert.Single(taps));
    }

    [Fact]
    public void FamilyBossMemberListCanExtendPastTheBottomOfTheDrawer()
    {
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Rectangle(rgba, new Rect(810, 0, 470, 86), new Scalar(31, 37, 50, 255), -1);
        Cv2.Rectangle(rgba, new Rect(814, 30, 144, 56), new Scalar(74, 89, 120, 255), -1);
        Cv2.Rectangle(rgba, new Rect(968, 30, 145, 56), new Scalar(16, 19, 25, 255), -1);
        BountyRosterPage? Read() => BountyRosterPage.Read(default, rgba, hasFamilyTab: false, familyOnly: true);
        foreach (var color in new[] { new Scalar(74, 89, 120, 255), new Scalar(232, 181, 48, 255), Scalar.White })
        {
            Cv2.Rectangle(rgba, new Rect(1150, 708, 120, 12), color, -1);
            Assert.True(Read() is { Tab: BountyRecruitTab.Family, FamilyOnlyLayout: true });
        }
        // A bounty list has a third tab, even when its footer is blue.
        Cv2.Rectangle(rgba, new Rect(1124, 30, 145, 56), new Scalar(16, 19, 25, 255), -1);
        Cv2.Rectangle(rgba, new Rect(810, 675, 470, 45), new Scalar(37, 50, 74, 255), -1);
        Assert.Null(Read());
        Assert.Equal(BountyRecruitTab.Friends, BountyRosterPage.Read(default, rgba)?.Tab);
    }

    [Fact]
    public async Task FamilyBossReopensItsMemberListFromTheRememberedChatTab()
    {
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Rectangle(rgba, new Rect(990, 76, 18, 6), new Scalar(75, 90, 120, 255), -1);
        Cv2.Rectangle(rgba, new Rect(1220, 704, 30, 7), new Scalar(75, 90, 120, 255), -1);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        Assert.True(touch.TryStamp(1, out var stamp));
        var drawer = BountyRosterPage.Read(stamp, rgba, hasFamilyTab: false, familyOnly: true);
        Assert.Equal(BountyRecruitTab.Chat, drawer?.Tab);
        Assert.True(drawer!.Value.SelectSource(BountyRecruitTab.Family, touch));
        await Task.Run(() => Assert.True(device.Entered.Wait(TimeSpan.FromSeconds(2))));
        Assert.Equal(new ScreenPoint(885, 60), Assert.Single(device.Presses));
    }

    [LocalRoster]
    public async Task LiveRosterRejectsStaleInputAndRetriesTheSameAvailablePlayer()
    {
        var repository = FindRepository()!;
        string assets = Path.Combine(repository, "assets");
        using var image = Cv2.ImRead(Path.Combine(repository, RosterFile));
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var bgra = image.CvtColor(ColorConversionCodes.BGR2BGRA);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var reader = new GameScreenReader(assets, dailyBounty: true);
        var invitations = new BountyRoomInvitations();
        await touch.Initialized;

        reader.PrepareUprightGray(rgba);
        Assert.True(touch.TryStamp(1, out var stale));
        stale = stale with { CapturedAt = stale.CapturedAt - Qpc.Milliseconds(500) };
        Assert.Equal(RoomRosterStep.Waiting, Scan(stale));
        Assert.Empty(device.Presses);
        Assert.False(invitations.WaitingForPress);

        Assert.True(touch.TryStamp(2, out var fresh));
        Assert.Equal(RoomRosterStep.Invited, Scan(fresh));
        Assert.True(invitations.WaitingForPress);
        await Task.Run(() => Assert.True(device.Entered.Wait(TimeSpan.FromSeconds(2))));
        for (int i = 0; i < 60 && !invitations.ConfirmPress(); i++) await Task.Delay(10);
        var button = Assert.Single(device.Presses);
        Assert.InRange(button.X, 1180, 1240);
        Assert.InRange(button.Y, 110, 160);
        Assert.Equal(1, invitations.CountFrom(BountyRecruitTab.Friends));

        RoomRosterStep Scan(FrameStamp frame)
        {
            var roster = BountyRosterPage.Read(frame, rgba);
            Assert.NotNull(roster);
            return RoomRosterScan.InviteVisible(roster.Value, [], bgra, bgra, reader, invitations, touch);
        }
    }

    private const string RosterFile = "tests/fixtures/experiments/2026-11-29/bounty-alt-invite/152-roster-stable.png";

    private static string? FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
        return null;
    }

    private sealed class LocalRosterAttribute : FactAttribute
    {
        public LocalRosterAttribute()
        {
            if (FindRepository() is not { } repo || !File.Exists(Path.Combine(repo, RosterFile)) ||
                !File.Exists(Path.Combine(repo, "assets/bounty-daily/recruit-invite.png")))
                Skip = "需要本机的实拍名单与邀请模板。";
        }
    }

    private static void Present(RegionRecruitment recruitment, long now, string channel, int seconds,
        Func<ScreenPoint, bool> tap, Func<bool> close, Action<string> status, string? notice = null)
    {
        List<OcrQueue.Word> words = [new("选择频道", 833, 426, 84, 28), new(channel, 1035, 426, 103, 28),
            new("发送消息", 993, 585, 104, 32)];
        if (notice is not null) words.Add(new(notice, 911, 640, 263, 27));
        using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.White);
        Cv2.Rectangle(rgba, new Rect(952, 586, 37, 29), new Scalar(251, 209, 70, 255), -1);
        foreach (var word in words)
            Cv2.Rectangle(rgba, new Rect(word.X + 3, word.Y + 3, word.Width - 6, word.Height - 6), Scalar.Black, 2);
        using var bgra = rgba.CvtColor(ColorConversionCodes.RGBA2BGRA);
        Assert.True(recruitment.Run(now + Qpc.Milliseconds(seconds * 1000), words.ToArray(), bgra, bgra, rgba, tap, close, status));
    }
}
