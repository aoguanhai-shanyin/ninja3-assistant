using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class WeekendOni
{
    internal const string TeamRoomWaiting = "队伍至少需要[二两2]人|队员未准备";
    private int star = 1;
    private bool invited, enteredBattle, recheckQuota;
    private long nextInvite;
    private BountyRoomInvitations invites = new();
    private readonly RegionRecruitment region = new();
    private readonly TeamRoomWait roomWait = new();
    private bool lookingForRegionTeam, checkedRegion, joiningRegionTeam, regionQuota;
    private long searchUntil, guestAdmissionUntil;
    private static readonly Rect GuestHeader = new(428, 18, 151, 110);
    private readonly Mat guestRoomHeader = new();

    internal static bool CanStart(int selectedStar, int targetStar, bool invited, bool readyGuest) =>
        targetStar is >= 1 and <= 3 && selectedStar == targetStar &&
        (targetStar < 3 || invited && readyGuest);

    private bool ActOnOniPage(FrameStamp frame, TouchLoop touch, bool lobby)
    {
        var controls = new Rect(942, 597, 322, 118);
        bool won = Find("^挑战成功$", new(455, 8, 370, 128)) is not null &&
            Find("星", new(105, 15, 250, 61)) is not null &&
            Find("队长", new(0, 150, 85, 265)) is not null;
        bool lost = !won && Find("^失败$", new(302, 13, 698, 187)) is not null &&
            Find("本次对(?i:BOSS)造成伤害", new(385, 275, 280, 82)) is not null;
        if ((won || lost) && Tap(frame, touch,
            Find("^确定$", won ? new(540, 640, 230, 75) : new(515, 505, 250, 80))?.Center, 1100))
        {
            bool startedHere = battleArmed;
            battle.Reset(frame, touch);
            battleArmed = enteredBattle = false;
            recheckQuota = true;
            ResetInvites();
            if (won && startedHere)
            {
                Report($"已确认讨伐鬼族 {star} 星胜利。");
                victory?.Invoke();
            }
            else if (lost)
                Report(startedHere ? $"讨伐鬼族 {star} 星失败，重新检查剩余次数。" :
                    "已退出上次讨伐鬼族的失败结算。");
            else
                Report("已退出上次讨伐鬼族的胜利结算，将重新检查剩余次数。");
            return true;
        }
        if (BountyRosterPage.Read(frame, rgba, hasFamilyTab: false) is { } roster)
        {
            if (star == 3 && !returning)
            {
                if (roster.Tab == requestedRoster)
                {
                    long now = Qpc.Now;
                    if (roomWait.Expired(now))
                    {
                        roster.Close(touch);
                        return true;
                    }
                    if (regionRecruit && regionQuota && roster.Tab == BountyRecruitTab.Chat && region.Active)
                        return region.Run(now, words, evidence, bgra, rgba, at => Tap(frame, touch, at),
                            () => Tap(frame, touch, roster.Screen.Back), Report);
                    if (regionRecruit && regionQuota && roster.Tab == BountyRecruitTab.Friends &&
                        Find("聊天", new(966, 21, 170, 65)) is { } chat &&
                        region.Begin(now, at => Tap(frame, touch, at), chat.Center)) return true;
                    Recruit(frame, touch, roster);
                }
            }
            else roster.Close(touch);
            return true;
        }
        if (!lobby && Find(Name, Title) is null) return false;

        bool captainRoom = IsCaptainRoom(rgba);
        var button = captainRoom ? Find("出发", controls) : null;
        if (captainRoom && (button is not null || Find(TeamRoomWaiting, controls) is not null))
        {
            var selected = Find("([1-4一二三四])星", new(431, 74, 142, 57));
            if (returning || recheckQuota || !enteredBattle && roomWait.Expired(Qpc.Now))
            {
                if (Tap(frame, touch, new(55, 50)))
                {
                    battleArmed = false;
                    recheckQuota = true;
                }
                return true;
            }
            if (battleArmed)
            {
                if (enteredBattle) throw new InvalidOperationException("讨伐鬼族返回队伍前未确认结算，将重新检查。");
                return true;
            }
            if (selected is null) return true;
            int roomStar = "一二三四".IndexOf(selected.Value.Text[0]) + 1;
            if (roomStar == 0) roomStar = selected.Value.Text[0] - '0';
            if (roomStar != star)
            {
                Tap(frame, touch, new(55, 50));
                return true;
            }
            roomWait.Enter(Qpc.Now);
            if (squad.Enabled && !squad.Confirmed)
            {
                squad.Observe(frame, rgba);
                squad.Begin();
                return true;
            }
            if (star == 3)
            {
                bool ready = region.Sent && BountyTeamRoomPage.HasReadyGuest(rgba) ||
                    invites.HasInvitedTeammate(words, evidence, bgra,
                    slot => BountyTeamRoomPage.IsGuestReady(rgba, slot));
                if (!CanStart(roomStar, star, invited || region.Sent, ready))
                {
                    if (Qpc.Now >= nextInvite &&
                        Find("点击邀请好友", new(525, 346, 491, 67)) is { } slot)
                        Tap(frame, touch, new(slot.Center.X, 338));
                    return true;
                }
            }
            if (Tap(frame, touch, button?.Center, 1300))
            {
                battleArmed = true;
                Report($"开始讨伐鬼族 {star} 星。");
            }
            return true;
        }

        if (!lobby && (Find("全国排名", new(1040, 113, 240, 60)) is null ||
            Find("个人贡献点", new(0, 615, 175, 84)) is null)) return false;
        if (recheckQuota && roomWait.Entered) ResetInvites();
        recheckQuota = false;
        if (returning || lookingForRegionTeam)
        {
            Tap(frame, touch, new(62, 48), 1000);
            return true;
        }
        if (battleArmed)
        {
            if (enteredBattle) throw new InvalidOperationException("讨伐鬼族返回活动前未确认结算，将重新检查。");
            return true;
        }
        var points = Find(@"^[0-9]{1,6}$", new(10, 670, 142, 48));
        if (points is { } score && int.TryParse(score.Text, out int contribution) &&
            WeekendOniLobby.NextContributionReward(rgba, contribution) is { } reward)
        {
            Tap(frame, touch, reward, 950);
            return true;
        }
        if (WeekendOniLobby.NextStar(words, evidence, bgra) is { } next)
        {
            regionQuota = next == 3;
            if (next == 0)
            {
                if (points is null && WeekendOniLobby.NextContributionReward(rgba) is not null) return true;
                returning = true;
                return true;
            }
            star = next;
            if (regionRecruit && regionQuota && !checkedRegion)
            {
                if (Tap(frame, touch, new(62, 48), 900)) lookingForRegionTeam = true;
                return true;
            }
            var target = next switch { 1 => new ScreenPoint(145, 194), 2 => new(363, 299), _ => new(572, 185) };
            Tap(frame, touch, target, 850);
            return true;
        }
        return false;
    }

    private static bool IsCaptainRoom(Mat rgba)
    {
        static bool Captain(Vec4b color) => color.Item0 < 85 && color.Item1 > 136 && color.Item2 > 185;
        return Captain(rgba.At<Vec4b>(570, 351)) && Captain(rgba.At<Vec4b>(570, 429));
    }

    private void Recruit(FrameStamp frame, TouchLoop touch, BountyRosterPage roster)
    {
        if (invites.WaitingForPress) return;
        long now = Qpc.Now;
        if (now < nextInvite || roster.Tab != BountyRecruitTab.Friends)
        {
            if (roster.Tab != BountyRecruitTab.Friends && now >= nextInvite)
                roster.SelectSource(BountyRecruitTab.Friends, touch);
            else roster.Close(touch);
            return;
        }
        navigation.ReadHall(rgba);
        var player = roster.OnlinePlayers(words, evidence, bgra, navigation,
                roster.FirstOfflineRow(evidence, bgra, navigation))
            .FirstOrDefault(candidate => !invites.AlreadyInvited(candidate));
        if (player is not null && invites.Invite(roster, player, touch))
        {
            nextInvite = now + Qpc.Milliseconds(15_000);
            nextTap = now + Qpc.Milliseconds(850);
            return;
        }
        if (BountyRosterPage.ReadStablePage(evidence, bgra) is not null && roster.Close(touch))
        {
            nextInvite = now + Qpc.Milliseconds(15_000);
            nextTap = now + Qpc.Milliseconds(850);
        }
    }

    private void ResetInvites()
    {
        invited = false;
        invites = new();
        region.Reset();
        checkedRegion = joiningRegionTeam = lookingForRegionTeam = false;
        nextInvite = searchUntil = guestAdmissionUntil = 0;
        roomWait.Reset();
        guestRoomHeader.Release();
    }

    private bool ReadRegionTeam(FrameStamp frame, TouchLoop touch)
    {
        if (lookingForRegionTeam && RegionalBossChat.Visible(rgba, rgba: true))
        {
            long now = Qpc.Now;
            if (searchUntil == 0) searchUntil = now + Qpc.Milliseconds(8_000);
            var chat = RegionalBossChat.Read(words, evidence, bgra, oni: true);
            if (regionQuota && chat.RegionSelected && Tap(frame, touch, chat.Join, 900))
            {
                roomWait.Reset();
                guestRoomHeader.Release();
                lookingForRegionTeam = false;
                checkedRegion = joiningRegionTeam = true;
                guestAdmissionUntil = now + Qpc.Milliseconds(12_000);
                Report("已点击地区频道鬼族 3 星招募，等待队伍确认。");
                return true;
            }
            if (now < searchUntil && !chat.RegionSelected && chat.RegionTab is { } regionTab)
                Tap(frame, touch, regionTab, 700);
            if (now >= searchUntil && Tap(frame, touch, new(1210, 450), 700))
            {
                lookingForRegionTeam = false;
                checkedRegion = true;
                searchUntil = 0;
            }
            return true;
        }
        if (!joiningRegionTeam || enteredBattle) return false;
        long waiting = Qpc.Now;
        if (RegionalBossChat.Visible(rgba, rgba: true))
        {
            if (((roomWait.Entered ? roomWait.Expired(waiting) : waiting >= guestAdmissionUntil) ||
                Find("加入失败.{0,5}队伍已经开始战斗|队伍已满|队伍已解散",
                new(308, 230, 664, 272)) is not null) && Tap(frame, touch, new(1210, 450), 700))
            {
                ClearGuest();
                Report("地区频道鬼族 3 星招募已失效，改为自建队伍。");
            }
            return true;
        }
        if (Find("^挑战成功$|^失败$", new(302, 8, 698, 187)) is not null) return false;
        if (Find("队伍已满|队伍已解散|队伍不存在|加入队伍失败", new(308, 230, 664, 272)) is not null)
        {
            if (Find("^确定$", new(444, 465, 393, 159)) is { } close) Tap(frame, touch, close.Center);
            ClearGuest();
            return true;
        }
        bool oniRoom = Find(Name, Title) is not null && Find("鬼族全明星", new(413, 17, 211, 61)) is not null;
        if (!oniRoom)
        {
            if (roomWait.Entered ? !roomWait.Expired(waiting) : waiting < guestAdmissionUntil) return true;
            ClearGuest();
            return false;
        }
        if (Find("[3三]星", new(431, 74, 142, 57)) is null)
        {
            if (Tap(frame, touch, new(55, 50))) ClearGuest();
            return true;
        }
        if (!roomWait.Entered) lastProgress = waiting;
        roomWait.Enter(waiting);
        using var header = new Mat(rgba, GuestHeader);
        header.CopyTo(guestRoomHeader);
        var room = navigation.ReadTeamRoomFooter(frame);
        if (room.HasValue || roomWait.Expired(waiting) || returning)
            UpdateGuestRoom(room ?? new(frame, GameScene.TeamRoom), touch, waiting);
        return true;
    }

    private bool GuestRoomHeaderMatches()
    {
        if (guestRoomHeader.Empty()) return false;
        using var current = new Mat(rgba, GuestHeader);
        return Cv2.Norm(guestRoomHeader, current, NormTypes.L1) <= 8d * GuestHeader.Width * GuestHeader.Height * 4;
    }

    private void UpdateGuestRoom(GameScreen room, TouchLoop touch, long now)
    {
        if (!returning && !roomWait.Expired(now) && squad.Enabled && !squad.Confirmed)
        {
            squad.Observe(room.Frame, rgba);
            squad.Begin();
            return;
        }
        nextRead = now + Qpc.Milliseconds(260);
        var state = roomWait.HandoffGuest(room, touch, now, new(55, 50), leave: returning);
        if (state == GuestRoomHandoff.ExitRequested)
        {
            nextTap = now + Qpc.Milliseconds(700);
            lastProgress = now;
            ClearGuest();
            return;
        }
        if (state == GuestRoomHandoff.Waiting) return;
        battleArmed = true;
        Report("已进入地区频道鬼族 3 星队伍，等待队长开战。");
    }

    private void ClearGuest()
    {
        joiningRegionTeam = battleArmed = false;
        guestRoomHeader.Release();
        roomWait.Reset();
        squad.Reset();
    }
}
