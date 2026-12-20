using OpenCvSharp;

namespace Ninja3Worker;

// Feed archived game frames through the production policy. Advance the recording
// only after the expected input has been released, including the end of a swipe.
internal static partial class ActivitySettlementReplay
{
    private sealed class NavigationHold(TaskMenuNavigation navigation, TaskMenuDestination target) : IFramePolicy
    {
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Completion => completion.Task;
        private int frames;
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) => navigation.Recognize(stamp, pixels);
        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            if (!navigation.ReturnToHome(stamp, touch, target))
                completion.TrySetException(new InvalidOperationException("Unrelated task started on an unconfirmed page."));
            else if (++frames >= 4)
                completion.TrySetResult();
        }
    }
    // Game input is accepted immediately. The displayed card page can lag behind that input.
    private sealed class DelayedCardFrames(ReplayDevice device, byte[][] frames, int detailIndex) : IFrameSource
    {
        private int latest;
        private long changedAt;
        private int freshFrames;

        public void Capture(Span<byte> pixels)
        {
            int index = device.Index;
            if (index != latest)
            {
                latest = index;
                changedAt = Qpc.Now;
                freshFrames = 0;
            }
            // After the hold, one previous page briefly reappears between fresh frames.
            long age = Qpc.Now - changedAt;
            int displayed = index;
            if (index > 0 && age < Qpc.Milliseconds(480))
                displayed = index - 1;
            else if (index == detailIndex + 2 && age < Qpc.Milliseconds(660))
                displayed = detailIndex; // A stale detail dialog arrives after the slot has already been selected.
            else if (index > 0 && ++freshFrames == 3)
                displayed = index - 1;
            frames[displayed].CopyTo(pixels);
        }
    }

    private sealed class CompletedWeekendProbe : IFramePolicy, IDisposable
    {
        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) { }
        public void Decide(FrameStamp stamp, TouchLoop touch) { }
        public void Dispose() { }
    }

    private sealed class BrawlCastFrames(byte[] queued, byte[] ready, byte[] spent, MockTouch touch, ScreenPoint button) : IFrameSource
    {
        private int frames;
        public void Capture(Span<byte> pixels)
        {
            byte[] current = ++frames <= 12 ? queued : touch.Presses.Count(point => NearNinjutsu(point, button)) >= 2 ? spent : ready;
            current.AsSpan().CopyTo(pixels);
        }
    }

    private static bool NearNinjutsu(ScreenPoint point, ScreenPoint button) =>
        Math.Abs(point.X - button.X) <= 10 && Math.Abs(point.Y - button.Y) <= 10;

    private sealed class BrawlRopeFrames(byte[] queued, byte[] above, byte[] below, byte[] ground, MockTouch touch) : IFrameSource
    {
        private int frames;
        public void Capture(Span<byte> pixels)
        {
            int hops = touch.Presses.Count(point => point == new ScreenPoint(1090, 630));
            (++frames <= 12 ? queued : hops == 0 ? above : hops == 1 ? below : ground).AsSpan().CopyTo(pixels);
        }
    }
    public static async Task<object> Verify(string activity, string repository, string assets, string? plugin = null)
    {
        if (plugin is not null && activity is not ("family-boss-roster" or "warm-snow-safe-room" or "bounty-quick-join"))
            throw new ArgumentException($"This replay does not load a strategy DLL: {activity}");
        const string runs = "tests/fixtures/runtime/intelligence-simulation/runs/";
        const string old = runs + "20261116-181439-683900/";
        const string recent = runs + "20261123-103048-947400/";
        const string weekend = "tests/fixtures/evidence/2026-11-21/weekend-activity/";
        const string abyss = "tests/fixtures/experiments/abyss/2026-11-20/";
        const string cards = "tests/fixtures/evidence/2026-12-02/185-family-cards/";
        await using var ocr = new OcrQueue(assets);
        bool brawlFlow = activity is "weekend-brawl" or "weekend-brawl-rope" or "weekend-brawl-ninjutsu" or
            "weekend-brawl-ninjutsu-wallet" or
            "weekend-brawl-goals" or "weekend-brawl-card-equip" or "weekend-brawl-shop" or "weekend-brawl-shop-insufficient" or
            "weekend-brawl-shop-repeat";
        bool oniFlow = activity is "weekend-oni-entry" or "weekend-oni-combat" or "weekend-oni-reward-priority" or "weekend-oni-onnx";
        using var weekendModels = brawlFlow && Directory.Exists(Path.Combine(assets, "weekend-brawl-hud"))
            ? await WeekendActivityModels.Open(assets, "brawl")
            : oniFlow && Directory.Exists(Path.Combine(assets, "weekend-oni-ui"))
                ? await WeekendActivityModels.Open(assets, "oni") : null;
        switch (activity)
        {
            case "maintenance":
                return await VerifyMaintenance(repository, assets, ocr);
            case "brawl-other-task-recovery":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var daily = new DailySequence(messages.Enqueue, navigation: navigation);
                bool started = false;
                daily.Add("深渊备战", () =>
                {
                    if (started) throw new InvalidOperationException("The interrupted task started twice.");
                    started = true;
                    var policy = new CompletedWeekendProbe();
                    return new(policy, policy, Task.CompletedTask, () => { });
                });
                var replay = await Run(daily, daily.Completion, [
                    new(frames + "trail.png", 640, 666, 20), new(frames + "result-cave.png", 1067, 657, 32),
                    new(frames + "chest-help.png", 650, 24), new(frames + "lobby.png", 50, 45),
                    new(frames + "intro.png", 65, 55), new(frames + "hall.png", 65, 50, 20),
                    new(SquadHome)], true);
                if (!started || messages.Any(line => line.Contains("超时") || line.Contains("结算")))
                    throw new InvalidOperationException("A different task must resume without counting the escaped battle.");
                using var activeNavigation = new TaskMenuNavigation(assets, ocr);
                var wait = new NavigationHold(activeNavigation, TaskMenuDestination.Abyss);
                var active = await Run(wait, wait.Completion, [new(frames + "battle.png")], true);
                return new { verified = true, replay, noBlindExitDuringBattle = active };
            }
            case "brawl-rotate-recovery":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                bool started = false;
                using var rotation = new WeekendRotation(assets, ocr,
                    WeekendRotation.ParseOptions("brawl=unlimited"), (id, goal) =>
                    {
                        if (id != "brawl" || goal != "unlimited") throw new InvalidOperationException("The configured goal changed.");
                        started = true;
                        var policy = new CompletedWeekendProbe();
                        return Task.FromResult(new DailySequence.Entry(policy, policy, Task.CompletedTask, () => { }));
                    }, _ => { }, () => new(2026, 12, 5, 12, 0, 0, TimeSpan.FromHours(8)));
                var replay = await Run(rotation, rotation.Completion, [
                    new(frames + "trail.png", 640, 666, 20), new(frames + "result.png", 1090, 659, 30),
                    new(frames + "lobby.png")], true);
                if (!started) throw new InvalidOperationException("The rotation did not resume the configured Brawl run.");
                return new { verified = true, replay };
            }
            case "family-ss-plus-invite":
            {
                const string invite = "tests/fixtures/evidence/2026-12-06/invite-navigation/family-ss-plus-composed.png";
                var explicitGrade = await Check(null, "最高 S");
                var unreadableTitle = await Check(image =>
                    Cv2.Rectangle(image, new Rect(545, 191, 245, 40), new Scalar(16, 29, 45), -1), "未能确认队伍邀请");
                return new { verified = true, explicitGrade, unreadableTitle };

                async Task<object> Check(Action<Mat>? compose, string expected)
                {
                    var messages = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    bool started = false;
                    using var navigation = new TaskMenuNavigation(assets, ocr,
                        _ => throw new InvalidOperationException("Unsupported invitations must not be accepted."), messages.Enqueue);
                    using var daily = new DailySequence(messages.Enqueue, navigation: navigation);
                    daily.Add("测试日常", () =>
                    {
                        started = true;
                        var policy = new CompletedWeekendProbe();
                        return new(policy, policy, Task.CompletedTask, () => { });
                    });
                    var replay = await Run(daily, daily.Completion,
                        [new(invite, 468, 525, 15, Compose: compose), new(SquadHome)], true);
                    if (!started || !messages.Any(message => message.Contains(expected)))
                        throw new InvalidOperationException("The unsupported family invitation did not release the next task.");
                    return replay;
                }
            }
            case "multi-open-menu-recovery":
            {
                const string root = "tests/fixtures/evidence/2026-11-28/multi-open/";
                using var selection = Read(root + "squad-selection-185.png");
                using var squad = Read(SquadEvidence + "101759-082887-home-squad.png");
                using var squadPrompt = Read(SquadEvidence + "102026-648060-enable-one.png");
                using var sprint = Read(root + "battle-pass-sprint-152.png");
                using var home = Read("tests/fixtures/evidence/2026-11-28/daily-exploration/081246-oni185-start-home.png");
                using var closedAbyss = Read(root + "abyss-closed-152.png");
                using var bounty = Read(root + "bounty-menu-185.png");
                if (BountySquadSelection.RecoveryPoint(selection) != new ScreenPoint(457, 612) ||
                    BountySquadSelection.RecoveryPoint(squad) != new ScreenPoint(45, 35) ||
                    BountySquadSelection.RecoveryPoint(home) is not null ||
                    !BountySquadSelection.ActiveOverlay(squadPrompt) || BountySquadSelection.ActiveOverlay(home) ||
                    BattlePassPage.Read(sprint).Section != BattlePassSection.SprintNotice ||
                    BattlePassPage.Read(home).Section != BattlePassSection.None ||
                    !AbyssVision.AdventureLayout(closedAbyss) || AbyssVision.AdventureLayout(bounty))
                    throw new InvalidOperationException("双开实机菜单恢复边界识别错误。");
                return new { verified = true, squadSelection = true, squadSetup = true, sprintNotice = true };

                Mat Read(string file)
                {
                    using var image = Cv2.ImRead(Path.Combine(repository, file));
                    return image.CvtColor(ColorConversionCodes.BGR2RGBA);
                }
            }
            case "team-room-handoff":
            {
                using var reader = new GameScreenReader(assets, navigation: true);
                var ready = ReadFooter("ready");
                var prepared = ReadFooter("prepared");
                if (ready is not { Ready: { } readyAt } || prepared is not { Scene: GameScene.TeamRoom, Ready: null })
                    throw new InvalidOperationException("共用模板未区分「准备」和「取消准备」。");
                var wait = new TeamRoomWait();
                var mock = new MockTouch();
                using var touch = new TouchLoop(mock);
                await touch.Initialized;
                long now = Qpc.Now;
                var back = new ScreenPoint(65, 50);
                if (Tick(ready.Value, now, 1) != GuestRoomHandoff.Waiting)
                    throw new InvalidOperationException("未确认的队伍不应点击准备。");
                wait.Enter(now);
                if (Tick(ready.Value, now, 2) != GuestRoomHandoff.ReadyRequested ||
                    Tick(ready.Value, now + Qpc.Milliseconds(200), 3) != GuestRoomHandoff.Waiting ||
                    Tick(prepared.Value, now + Qpc.Milliseconds(800), 4) != GuestRoomHandoff.WaitingForCaptain)
                    throw new InvalidOperationException("组队交接应点击一次准备，识别已准备后等待队长。");
                await Task.Delay(130);
                if (Tick(prepared.Value, now + Qpc.Milliseconds(60_000), 5) != GuestRoomHandoff.ExitRequested)
                    throw new InvalidOperationException("组队等待 60 秒未开战时应请求退出。");
                await Task.Delay(130);
                if (!mock.Presses.SequenceEqual(new[] { readyAt, back }))
                    throw new InvalidOperationException("组队交接只能发送一次准备和一次退出。");
                return new { verified = true, presses = mock.Presses.ToArray(), fixture = "shared button templates and mock touch" };

                GuestRoomHandoff Tick(GameScreen room, long at, int sequence) =>
                    touch.TryStamp(sequence, out var stamp) ? wait.HandoffGuest(room with { Frame = stamp }, touch, at, back) :
                    throw new InvalidOperationException("无法创建组队交接测试帧。");

                GameScreen? ReadFooter(string name)
                {
                    using var bgr = Cv2.ImRead(Path.Combine(assets, name + ".png"));
                    using var button = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
                    using var rgba = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
                    using var slot = new Mat(rgba, new Rect(1010, 632, button.Width, button.Height));
                    button.CopyTo(slot);
                    reader.ReadHall(rgba);
                    return reader.ReadTeamRoomFooter(default);
                }
            }
            case "ocr-static-workshop":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/ocr-static/";
                long before = ocr.Submissions;
                using var workshop = new CreativeWorkshop(assets, ocr, _ => { },
                    clock: () => new(2026, 11, 29, 12, 0, 0, TimeSpan.FromHours(8)));
                var replay = await Run(workshop, workshop.Completion, [
                    new(frames + "04-home.png", 142, 450, 15),
                    new(frames + "06-workshop-home.png", 170, 451),
                    new(frames + "07-workshop-challenge.png", 1066, 52, 12),
                    new(frames + "08-workshop-tasks.png", 1146, 78),
                    new(frames + "09-workshop-challenge.png", 57, 45),
                    new(frames + "05-hall.png", 77, 53),
                    new(frames + "30-home-again.png")], true);
                if (ocr.Submissions != before)
                    throw new InvalidOperationException("工坊导航和已领取任务不应提交 OCR。");
                return new { verified = true, replay };
            }
            case "ocr-static-oni":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/ocr-static/";
                var sunday = new DateTimeOffset(2026, 11, 29, 17, 0, 0, TimeSpan.FromHours(8));
                long before = ocr.Submissions;
                using var oni = new WeekendOni(assets, ocr, 2, _ => { }, clock: () => sunday);
                var replay = await Run(oni, oni.Completion, [
                    new(frames + "13-hall-next.png", 1117, 390, 12),
                    new(frames + "14-oni-intro.png", 1071, 635, 12),
                    new(frames + "15-oni-levels.png", 62, 48, 10),
                    new(frames + "17-oni-intro-back.png", 77, 53),
                    new(frames + "30-home-again.png")], true);
                if (ocr.Submissions - before != 1)
                    throw new InvalidOperationException("鬼族往返流程只应识别一次大厅次数和贡献点。");
                return new { verified = true, replay };
            }
            case "ocr-static-recruitment":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/ocr-static/";
                using var reader = new GameScreenReader(assets, navigation: true, dailyBounty: true);
                var poster = new RegionRecruitment(teamChannel: true);
                var touches = new List<ScreenPoint>();
                long now = Qpc.Now;
                poster.Begin(now, Tap, new(1196, 59));
                if (Feed("22-bounty-recruit.png", 1) || !Feed("24-bounty-channel-next.png", 2) ||
                    !Feed("25-bounty-channel-next.png", 3) || !Feed("26-bounty-channel-wrap.png", 4) ||
                    Feed("26-bounty-channel-wrap.png", 5) || touches.Count != 4 ||
                    touches[1].X != 1212 || touches[2].X != 1212 || touches[3] is not { X: >= 1000 and <= 1100, Y: >= 580 and <= 630 })
                    throw new InvalidOperationException("组队招募应只滚动非目标频道，并在识别到目标频道后只点击发送一次。");
                return new { verified = true, touches };

                bool Feed(string file, int index)
                {
                    using var bgr = Cv2.ImRead(Path.Combine(repository, frames + file));
                    using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
                    reader.DeclineTeamInvitation(rgba);
                    return poster.SelectTeamByImage(now + Qpc.Milliseconds(index * 350), reader, rgba, Tap);
                }
                bool Tap(ScreenPoint point) { touches.Add(point); return true; }
            }
            case "family-handoff-from-region-chat":
            {
                const string home = "tests/fixtures/evidence/2026-11-29/ocr-static/37-home.png";
                var transitions = new List<object>();
                foreach (string label in new[] { "家族首领", "家族战", "地区首领" })
                {
                    using var navigation = new TaskMenuNavigation(assets, ocr);
                    using var sequence = new DailySequence(_ => { }, navigation: navigation);
                    sequence.Add(label, () =>
                    {
                        var done = new CompletedWeekendProbe();
                        return new(done, done, Task.CompletedTask, () => { });
                    });
                    transitions.Add(await Run(sequence, sequence.Completion, label == "地区首领"
                        ? [new(home, Compose: RegionalChatColors)]
                        : [new(home, 1210, 450, Compose: RegionalChatColors), new(home)], true));
                }
                return new { verified = true, transitions };

                static void RegionalChatColors(Mat bgr)
                {
                    // Only paint the fixed color signatures the production chat reader samples.
                    foreach (int y in new[] { 110, 230, 400, 590 }) bgr.Set(y, 3, new Vec3b(210, 230, 246));
                    foreach (int x in new[] { 90, 275, 460, 640 }) bgr.Set(20, x, new Vec3b(135, 96, 72));
                }
            }
            case "weekend-rotation-invitation":
            {
                const string invite = "tests/fixtures/experiments/2026-11-29/bounty-alt-invite/185-popup.png";
                const string frames = "tests/fixtures/evidence/2026-11-29/ocr-static/";
                var choices = new List<(string, string)>();
                using var rotation = new WeekendRotation(assets, ocr, WeekendRotation.ParseOptions("oni=daily"), (id, mode) =>
                {
                    choices.Add((id, mode));
                    var done = new CompletedWeekendProbe();
                    return Task.FromResult(new DailySequence.Entry(done, done, Task.CompletedTask, () => { }));
                }, _ => { });
                var weekendReplay = await Run(rotation, rotation.Completion,
                    [new(invite, 463, 525, 12), new(frames + "37-home.png", 865, 600), new(frames + "13-hall-next.png")], true);
                if (!choices.SequenceEqual([("oni", "daily")]))
                    throw new InvalidDataException("周末活动处理邀请后未继续识别开放的讨伐鬼族。");
                using var family = new FamilyWarActivity(assets, ocr, true, false, _ => { });
                var familyReplay = await Run(family, family.Completion, [new(invite, 463, 525, 12), new(frames + "37-home.png")], false);
                return new { verified = true, weekendReplay, familyReplay };
            }
            case "weekend-rotation":
            {
                const string oni = "tests/fixtures/evidence/2026-11-28/daily-exploration/";
                const string activeOni = "tests/fixtures/evidence/2026-11-28/oni/rotation-open.png";
                const string home = oni + "081246-oni185-start-home.png";
                const string alternateHome = "tests/fixtures/evidence/2026-11-28/multi-open/weekend-home-152.png";
                var saturday = new DateTimeOffset(2026, 11, 28, 9, 0, 0, TimeSpan.FromHours(8));
                var options = WeekendRotation.ParseOptions("multiplayer=7,samescreen=5,oni=daily");
                if (!WeekendRotation.IsOpen(saturday) || WeekendRotation.IsOpen(saturday.AddDays(2)))
                    throw new InvalidOperationException("周末检测时段错误。");
                var traces = new List<object>();
                foreach (var (file, expected, goal) in new[]
                {
                    (activeOni, "oni", "daily"),
                    (weekend + "48-02-after-swipe-0.png", "multiplayer", "7")
                })
                {
                    var choices = new List<(string, string)>();
                    using var probe = new WeekendRotation(assets, ocr, options, (id, mode) =>
                    {
                        choices.Add((id, mode));
                        var done = new CompletedWeekendProbe();
                        return Task.FromResult(new DailySequence.Entry(done, done, Task.CompletedTask, () => { }));
                    }, _ => { }, () => saturday);
                    traces.Add(await Run(probe, probe.Completion, [
                        .. (expected == "oni"
                            ? new ReplayStep[] { new("tests/fixtures/evidence/2026-11-28/multi-open/oni-roster-152.png", 750, 350) }
                            : Array.Empty<ReplayStep>()),
                        expected == "oni"
                            ? new("tests/fixtures/evidence/2026-11-28/multi-open/abyss-closed-152.png", 52, 56)
                            : new("tests/fixtures/evidence/2026-11-28/multi-open/bounty-menu-185.png", 60, 50),
                        new(expected == "oni" ? alternateHome : home, 865, 600),
                        new(oni + "081305-oni185-hall.png", 1050, 400, SwipeEnd: new(300, 400)),
                        new(file)], true));
                    if (!choices.SequenceEqual([(expected, goal)]))
                        throw new InvalidOperationException("周末自动选择未沿用对应的目标。");
                }
                foreach (var (file, enabled, retry) in new[]
                {
                    (oni + "081325-oni185-hall-right.png", options, true),
                    (activeOni, WeekendRotation.ParseOptions("multiplayer=7"), false)
                })
                {
                    using var probe = new WeekendRotation(assets, ocr, enabled,
                        (_, _) => throw new InvalidOperationException("关闭或未启用的活动不得启动。"),
                        _ => { }, () => saturday);
                    traces.Add(await Run(probe, probe.Completion, [new(file, 77, 53), new(home)], true));
                    if (probe.RecheckAt != (retry ? saturday.AddMinutes(10) : (DateTimeOffset?)null))
                        throw new InvalidOperationException("预告与未启用活动的复查规则错误。");
                }
                // The archived multiplayer card supplies the layout and footer. Change only the OCR title
                // to cover same-screen dispatch without treating this as a recording of that event.
                using var board = Cv2.ImRead(Path.Combine(repository, weekend + "48-02-after-swipe-0.png"));
                using var pixels = board.CvtColor(ColorConversionCodes.BGR2BGRA);
                OcrQueue.Word[] sameScreen = [new("同屏竞速", 1000, 131, 240, 92),
                    new("1天08小时后结束", 1060, 642, 188, 28)];
                if (WeekendRotation.ReadHall(sameScreen, pixels, pixels) is not { Id: "samescreen", Open: true } ||
                    options["samescreen"] != "5")
                    throw new InvalidOperationException("同屏竞速没有匹配独立的目标。");
                return new { verified = true, traces, sameScreenTitle = "synthetic" };
            }
            case "weekend-brawl-advance-wait":
            case "weekend-brawl-advance-timeout":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                const string scenery = "tests/fixtures/evidence/2026-12-06/brawl-advance-recovery/185-after-advance-no-hud.png";
                var notices = new List<string>();
                var matches = new WeekendMatchProgress();
                var device = new MockTouch();
                using var touch = new TouchLoop(device);
                await touch.Initialized;
                long offset = 0, sequence = 0;
                int finished = 0;
                using var brawl = new WeekendBrawl(assets, ocr, "1", matches, notices.Add, () => finished++,
                    () => new(2026, 12, 6, 11, 50, 0, TimeSpan.FromHours(8)), progressClock: () => Qpc.Now + offset);
                await Feed(frames + "result.png", () => device.UpCount == 1);
                offset = Qpc.Milliseconds(125_000);
                await Feed(scenery, () => false, hold: true);
                if (device.DownCount != 1 || finished != 0 || brawl.Completion.IsCompleted ||
                    !notices.Any(message => message.Contains("等待下一战场或大厅", StringComparison.Ordinal)))
                    throw new InvalidOperationException("晋级过场不得盲点、提前结算或重开活动。");
                if (activity == "weekend-brawl-advance-timeout")
                {
                    offset = Qpc.Milliseconds(361_000);
                    try { await Feed(scenery, () => false, hold: true); }
                    catch (TimeoutException ex) when (ex.Message.Contains("未确认下一战场", StringComparison.Ordinal))
                    {
                        return new { verified = true, activity, matches = matches.Completed };
                    }
                    throw new InvalidOperationException("晋级过场必须有等待上限。");
                }
                offset = Qpc.Milliseconds(318_000);
                await Feed(frames + "match-confirm.png", () => device.UpCount == 2);
                await Feed(frames + "result-cave.png", () => device.UpCount == 3);
                await Feed(frames + "lobby.png", () => brawl.Completion.IsCompleted);
                if (finished != 1 || matches.Completed != 1 ||
                    !notices.Any(message => message.Contains("宝箱积分 +29", StringComparison.Ordinal)) ||
                    !notices.Any(message => message.Contains("宝箱积分 +28", StringComparison.Ordinal)))
                    throw new InvalidOperationException("两轮积分应分别确认，回到大厅才计为一场。");
                return new { verified = true, activity, matches = matches.Completed };

                async Task Feed(string file, Func<bool> done, bool hold = false)
                {
                    using var image = Cv2.ImRead(Path.Combine(repository, file));
                    byte[] pixels = SimulationReplay.ToCapture(image);
                    long until = Qpc.Now + Qpc.Milliseconds(hold ? 300 : 6_000);
                    while (!done() && Qpc.Now < until)
                    {
                        if (!touch.TryStamp(++sequence, out var stamp)) throw new InvalidOperationException("Replay paused.");
                        brawl.Recognize(stamp, pixels);
                        brawl.Decide(stamp, touch);
                        await Task.Delay(30);
                    }
                    if (!hold && !done()) throw new InvalidOperationException($"Replay stopped at {file}.");
                }
            }
            case "weekend-brawl":
            case "weekend-brawl-archive":
            {
                bool currentBrawl = activity == "weekend-brawl";
                string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152" + (currentBrawl ? "-live/" : "/");
                var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                var matches = new WeekendMatchProgress();
                int finished = 0;
                using var brawl = new WeekendBrawl(assets, ocr, currentBrawl ? "2" : "1", matches, notices.Enqueue,
                    () => Interlocked.Increment(ref finished),
                    () => new(2026, 12, 5, 9, 5, 0, TimeSpan.FromHours(8)), models: weekendModels);
                ReplayStep[] clips = currentBrawl ? [
                    new(frames + "hall.png", 1119, 390, 20),
                    new(frames + "guide-1.png", 1097, 653, 24),
                    new(frames + "guide-2.png", 1097, 653, 24),
                    new(frames + "intro.png", 1070, 635, 24),
                    new(frames + "lobby.png", 887, 90, 24),
                    new(frames + "chest-help.png", 650, 24, 28, WaitSeconds: 5),
                    new(frames + "lobby.png", 1071, 669, 24),
                    new(frames + "match-confirm.png", 640, 496, 24),
                    new(frames + "relay.png", 639, 701, 24),
                    new(frames + "trail.png", 640, 666, 24),
                    new(frames + "battle-end.png", 641, 689, 25),
                    new(frames + "result.png", 1067, 657, 30),
                    new(frames + "lobby.png", 887, 90, 24),
                    new(frames + "chest-help.png", 650, 24, 28, WaitSeconds: 5),
                    new(frames + "lobby.png", 1071, 669, 24),
                    new(frames + "match-confirm.png", 640, 496, 24),
                    new(frames + "trail.png", 640, 666, 24),
                    new(frames + "battle-end-overlay.png", 641, 689, 25),
                    new(frames + "result-cave.png", 1067, 657, 30),
                    new(frames + "lobby.png")] : [
                    new(frames + "lobby.png", 1045, 671, 24),
                    new(frames + "match-confirm.png", 642, 499, 24),
                    new(frames + "battle-end.png", 641, 689, 25),
                    new(frames + "result.png", 1090, 659, 30),
                    new(frames + "lobby.png")];
                int expected = currentBrawl ? 2 : 1;
                return await Run(brawl, brawl.Completion, clips, true,
                    () => Volatile.Read(ref finished) == expected && matches.Completed == expected &&
                        (currentBrawl ? notices.Any(line => line.Contains("宝箱积分 +29")) &&
                            notices.Any(line => line.Contains("宝箱积分 +28")) && notices.Any(line => line.Contains("积分宝箱 3/3，银箱 0/1")) :
                            notices.Any(line => line.Contains("宝箱积分 +41"))));
            }
            case "weekend-brawl-ninjutsu":
            case "weekend-brawl-ninjutsu-wallet":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-185-survival/";
                using var sealedBgr = Cv2.ImRead(Path.Combine(repository, frames + "ninjutsu-sealed.png"));
                using var sealedRgba = new Mat();
                Cv2.CvtColor(sealedBgr, sealedRgba, ColorConversionCodes.BGR2RGBA);
                if (WeekendBrawl.ReadNinjutsu(sealedRgba) is not null)
                    throw new InvalidOperationException("Brawl tried to tap a sealed ninjutsu.");
                var casts = new List<ScreenPoint>();
                bool wallet = activity == "weekend-brawl-ninjutsu-wallet";
                if (wallet)
                    foreach (string file in new[] { "wallet-ring-cooling.jpg", "wallet-ring-partial.jpg", "spikes-near.png" })
                    {
                        using var blocked = Cv2.ImRead(Path.Combine(repository, frames + file));
                        using var pixels = blocked.CvtColor(ColorConversionCodes.BGR2RGBA);
                        if (WeekendBrawl.ReadNinjutsu(pixels) is not null)
                            throw new InvalidOperationException($"A partly charged blue icon was treated as full in {file}.");
                    }
                foreach (var (file, button) in wallet ? new[] { ("wallet-ring-ready.jpg", new ScreenPoint(64, 68)) } :
                    new[] { ("ninjutsu-lower.png", new ScreenPoint(64, 362)),
                        ("../weekend-brawl-live-185/feather-follow-up.jpg", new ScreenPoint(84, 382)) })
                {
                    var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    using var policy = new WeekendBrawl(assets, ocr, "unlimited", new(), notices.Enqueue, () => { },
                        () => new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                    var device = new MockTouch();
                    using var touch = new TouchLoop(device);
                    using var loop = new FrameLoop(new BrawlCastFrames(Pixels("../weekend-brawl-152-live/queue.png"),
                        Pixels(file), Pixels("ninjutsu-spent.png"), device, button), policy, touch);
                    var deadline = DateTime.UtcNow.AddSeconds(4);
                    while (!notices.Any(line => line.Contains("忍术图标已消耗")) && loop.Fault is null && DateTime.UtcNow < deadline)
                        await Task.Delay(20);
                    await touch.Pause();
                    var leftSide = device.Presses.Where(point => point.X < 150).ToArray();
                    if (loop.Fault is not null || touch.Fault is not null || leftSide.Length != 2 ||
                        !leftSide.All(point => NearNinjutsu(point, button)) ||
                        !notices.Any(line => line.Contains("忍术图标已消耗")))
                        throw new InvalidOperationException($"Brawl {file}: expected only {button}, got {string.Join(", ", leftSide)}. {string.Join(" ", notices)}",
                            loop.Fault ?? touch.Fault);
                    casts.Add(button);
                }
                return new { verified = true, activity, casts, sealedSkipped = true };

                byte[] Pixels(string file)
                {
                    using var bgr = Cv2.ImRead(Path.Combine(repository, frames + file));
                    if (bgr.Width != FrameLoop.Width || bgr.Height != FrameLoop.Height) throw new InvalidDataException(file);
                    using var rgba = new Mat();
                    Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
                    Cv2.Flip(rgba, rgba, FlipMode.X);
                    byte[] pixels = new byte[FrameLoop.BufferSize];
                    System.Runtime.InteropServices.Marshal.Copy(rgba.Data, pixels, 0, pixels.Length);
                    return pixels;
                }
            }
            case "weekend-brawl-rope":
            {
                const string ropeFrames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-185-rope/";
                using var above = Load(ropeFrames + "above.png");
                using var below = Load(ropeFrames + "below.png");
                using var ground = Load(ropeFrames + "ground.png");
                using var gray = new Mat();
                foreach (var (image, isRope) in new[] { (above, true), (below, true), (ground, false) })
                {
                    Cv2.CvtColor(image, gray, ColorConversionCodes.BGR2GRAY);
                    if (WeekendRopeTraversal.HasRope(gray) != isRope)
                        throw new InvalidOperationException($"Rope geometry mismatch, expected rope={isRope}.");
                }

                var device = new MockTouch();
                using var touch = new TouchLoop(device);
                var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var brawl = new WeekendBrawl(assets, ocr, "unlimited", new(), notices.Enqueue, () => { },
                    () => new(2026, 12, 5, 12, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                using var queue = Load("tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/queue.png");
                using var loop = new FrameLoop(new BrawlRopeFrames(Pixels(queue), Pixels(above), Pixels(below), Pixels(ground), device), brawl, touch);
                var deadline = DateTime.UtcNow.AddSeconds(5);
                while (!device.Presses.Any(IsDown) && loop.Fault is null && touch.Fault is null && DateTime.UtcNow < deadline)
                    await Task.Delay(20);
                await touch.Pause();
                ScreenPoint[] controls = device.Presses.Where(point => IsDown(point) || point == new ScreenPoint(1090, 630)).ToArray();
                int firstDown = Array.FindIndex(controls, IsDown);
                if (firstDown < 2 || loop.Fault is not null || touch.Fault is not null)
                    throw new InvalidOperationException($"Ground slide started before both rope hops, or never resumed: {string.Join(", ", controls)}. {string.Join(" ", notices)}",
                        loop.Fault ?? touch.Fault);

                using var traverse = new WeekendRopeTraversal(assets);
                Cv2.CvtColor(below, gray, ColorConversionCodes.BGR2GRAY);
                ScreenPoint player = new(372, 420);
                if (traverse.HasUpperPlatform(gray, player))
                    throw new InvalidOperationException("An empty rope was mistaken for an overhead platform.");
                using var platform = Cv2.ImRead(Path.Combine(assets, "weekend-rope", "platform-grass.png"), ImreadModes.Grayscale);
                if (platform.Empty()) throw new InvalidDataException("platform-grass.png");
                using var ledge = new Mat(gray, new Rect(409, 325, platform.Width, platform.Height));
                platform.CopyTo(ledge);
                if (!traverse.HasUpperPlatform(gray, player))
                    throw new InvalidOperationException("The recorded overhead platform was missed.");
                var pairDevice = new MockTouch();
                using var pairTouch = new TouchLoop(pairDevice);
                if (!pairTouch.TryStamp(1, out var stamp) || !traverse.Hop(stamp, gray, player, pairTouch, Qpc.Now))
                    throw new InvalidOperationException("The platform hop was not submitted.");
                var pairDeadline = DateTime.UtcNow.AddSeconds(2);
                while (pairDevice.DownCount < 2 && pairTouch.Fault is null && DateTime.UtcNow < pairDeadline)
                    await Task.Delay(15);
                await pairTouch.Pause();
                if (!pairDevice.Presses.SequenceEqual(new ScreenPoint[] { new(1090, 630), new(1090, 630) }))
                    throw new InvalidOperationException("The overhead platform needs two up presses and no down press.", pairTouch.Fault);
                return new { verified = true, activity, hopsBeforeSlide = firstDown, platformPresses = pairDevice.DownCount };

                static bool IsDown(ScreenPoint point) => point.X == 190 && point.Y >= 600;

                Mat Load(string file)
                {
                    var frame = Cv2.ImRead(Path.Combine(repository, file));
                    if (frame.Width == 1280 && frame.Height == 720) return frame;
                    frame.Dispose();
                    throw new InvalidDataException(file);
                }

                static byte[] Pixels(Mat image)
                {
                    using var rgba = new Mat();
                    Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
                    Cv2.Flip(rgba, rgba, FlipMode.X);
                    byte[] pixels = new byte[FrameLoop.BufferSize];
                    System.Runtime.InteropServices.Marshal.Copy(rgba.Data, pixels, 0, pixels.Length);
                    return pixels;
                }
            }
            case "weekend-brawl-sea-spikes":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-185-sea/";
                using var avoidance = new RaceAvoidance(brawl: true);
                using var far = Load("coral-far.png");
                using var near = Load("coral-near.png");
                using var flat = Load("flying-cards.png");
                if (avoidance.FindSeaSpike(far, 517) is not { X: >= 780 and <= 805 } ||
                    avoidance.FindSeaSpike(near, 517) is not { X: >= 580 and <= 610 } ||
                    avoidance.FindSeaSpike(flat, 517) is not null)
                    throw new InvalidOperationException("Sea coral spike was missed or a flying card was mistaken for ground coral.");
                long at = Qpc.Now;
                _ = avoidance.Dodge(far, [], at);
                _ = avoidance.Dodge(far, [], at + Qpc.Milliseconds(34));
                _ = avoidance.Dodge(near, [], at + Qpc.Milliseconds(68));
                var dodge = avoidance.Dodge(near, [], at + Qpc.Milliseconds(102));
                if (dodge != new ScreenPoint(1090, 630) || avoidance.LastDodge != "spike")
                    throw new InvalidOperationException($"Sea coral failed to trigger the jump: {dodge}, {avoidance.LastDodge}.");
                return new { verified = true, activity, dodge };

                Mat Load(string file)
                {
                    using var bgr = Cv2.ImRead(Path.Combine(repository, frames + file));
                    if (bgr.Width != 1280 || bgr.Height != 720) throw new InvalidDataException(file);
                    var rgba = new Mat();
                    Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
                    return rgba;
                }
            }
            case "weekend-brawl-fast-pit":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-185-pit/";
                using var avoidance = new RaceAvoidance(brawl: true);
                long now = Qpc.Now;
                var actions = new List<string>();
                int index = 0;
                foreach (var (name, milliseconds) in new[]
                {
                    ("175127-175099.jpg", 0), ("175127-350807.jpg", 176), ("175127-542630.jpg", 368),
                    ("175127-719446.jpg", 544), ("175127-894645.jpg", 720), ("175128-069473.jpg", 895)
                })
                {
                    using var bgr = Cv2.ImRead(Path.Combine(repository, frames + name));
                    using var pixels = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
                    var jump = avoidance.Dodge(pixels, [], now + Qpc.Milliseconds(milliseconds));
                    actions.Add($"{index}:{avoidance.ReadPlayer(pixels)}:{avoidance.BrawlHazardAhead}:{avoidance.LastDodge}:{jump}");
                    if (index < 4 && jump is not null || index == 3 && !avoidance.BrawlHazardAhead ||
                        index == 4 && (jump != new ScreenPoint(1090, 630) || avoidance.LastDodge != "pit"))
                        throw new InvalidOperationException("The falling approach was not protected and jumped before the edge: " +
                            string.Join(", ", actions));
                    index++;
                }
                return new { verified = true, activity, actions };
            }
            case "weekend-brawl-deep-reef":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-deep-reef/";
                using var avoidance = new RaceAvoidance(brawl: true);
                using var flat = Load("flat.jpg");
                using var approach = Load("approach.jpg");
                using var reef = Load("deep-reef.jpg");
                using var card = Load("../weekend-brawl-185-sea/flying-cards.png");
                if (avoidance.FindSeaSpike(reef, 513) is not { X: >= 775 and <= 805, Y: >= 650 } reefPoint ||
                    avoidance.FindSeaSpike(flat, 513) is not null || avoidance.FindSeaSpike(card, 513) is not null)
                    throw new InvalidOperationException("The deep coral in the pit was missed or the plain floor/cards were mistaken for coral.");

                long at = Qpc.Now;
                _ = avoidance.Dodge(approach, [], at);
                if (avoidance.Dodge(reef, [], at + Qpc.Milliseconds(50)) is not null || !avoidance.BrawlHazardAhead)
                    throw new InvalidOperationException("The first view of the deep reef should stop the down-flip while the jump is confirmed.");
                var dodge = avoidance.Dodge(reef, [], at + Qpc.Milliseconds(100));
                if (dodge != new ScreenPoint(1090, 630) || avoidance.LastDodge != "spike")
                    throw new InvalidOperationException("The deep reef must request a two-stage jump instead of a wall hop.");
                _ = avoidance.Dodge(flat, [], at + Qpc.Milliseconds(200));
                if (!avoidance.BrawlHazardAhead || avoidance.LastDodge is not null)
                    throw new InvalidOperationException("A brief miss must neither send a speculative jump nor resume down-flip.");
                _ = avoidance.Dodge(flat, [], at + Qpc.Milliseconds(550));
                if (avoidance.BrawlHazardAhead)
                    throw new InvalidOperationException("Stable clear ground must release the down-flip hold.");
                return new { verified = true, activity, reefPoint, dodge };

                Mat Load(string file)
                {
                    using var bgr = Cv2.ImRead(Path.Combine(repository, frames + file));
                    if (bgr.Width != 1280 || bgr.Height != 720) throw new InvalidDataException(file);
                    return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
                }
            }
            case "weekend-brawl-survival":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-185-survival/";
                using var avoidance = new RaceAvoidance(brawl: true,
                    spikeImage: Path.Combine(assets, "weekend-obstacles", "spike.png"));
                var found = new List<object>();
                foreach (var (file, runner, minimum, maximum) in new[]
                {
                    ("spikes-near.png", 412, 490, 630),
                    ("spikes-low-health.png", 390, 394, 535),
                    ("flat.png", 394, 0, 0)
                })
                {
                    using var frame = Cv2.ImRead(Path.Combine(repository, frames + file), ImreadModes.Grayscale);
                    if (frame.Empty()) throw new InvalidDataException(file);
                    var spike = avoidance.FindSpike(frame, 508, runner);
                    if (maximum == 0 ? spike is not null : spike is null || spike.Value.X < minimum || spike.Value.X > maximum)
                        throw new InvalidOperationException($"Unexpected brawl ground spike on {file}: {spike}.");
                    found.Add(new { file, spike });
                }
                return new { verified = true, activity, found };
            }
            case "weekend-brawl-goals":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                var traces = new List<object>();
                foreach (var (mode, silver, stops) in new[]
                {
                    ("daily", 0, true), ("silver", 0, false),
                    ("silver", 1, true), ("unlimited", 1, false)
                })
                {
                    var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                    using var brawl = new WeekendBrawl(assets, ocr, mode, new(), notices.Enqueue, () => { },
                        () => new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                    ReplayStep lobby = new(frames + "lobby.png", 887, 90, 24);
                    ReplayStep help = new(frames + "chest-help.png", 650, 24, 28, WaitSeconds: 5,
                        Compose: silver == 1 ? MarkSilverClaimed : null);
                    ReplayStep[] steps = stops ? [lobby, help, new(frames + "lobby.png")] :
                        [lobby, help, new(frames + "lobby.png", 1071, 669, 24),
                            new(frames + "match-confirm.png", 640, 496, 24), new(frames + "queue.png")];
                    try
                    {
                        var trace = await Run(brawl, brawl.Completion, steps, stops,
                            () => notices.Any(line => line.Contains($"积分宝箱 3/3，银箱 {silver}/1")));
                        traces.Add(new { mode, silver, trace });
                    }
                    catch (InvalidOperationException error)
                    {
                        throw new InvalidOperationException($"Brawl {mode}, silver {silver}/1: {string.Join(" ", notices)}", error);
                    }
                }
                return new { verified = true, activity, traces };

                static void MarkSilverClaimed(Mat image)
                {
                    // The recorded UI shows 0/1 silver. Only replace that digit.
                    Cv2.Rectangle(image, new Rect(552, 592, 20, 24), new Scalar(175, 129, 139), -1);
                    Cv2.PutText(image, "1", new Point(554, 612), HersheyFonts.HersheySimplex,
                        .72, Scalar.White, 2, LineTypes.AntiAlias);
                }
            }
            case "weekend-brawl-card-equip":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var brawl = new WeekendBrawl(assets, ocr, "daily", new(), notices.Enqueue, () => { },
                    () => new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                return await Run(brawl, brawl.Completion, [
                    new(frames + "deck.png", 672, 559, 24),
                    new(frames + "auto-card-ice.png", 923, 570, 24),
                    new(frames + "auto-deck-one.png", 959, 559, 24),
                    new(frames + "auto-card-ghost.png", 923, 570, 24),
                    new(frames + "auto-deck-full.png")], false,
                    () => notices.Any(line => line.Contains("1/3")) && notices.Any(line => line.Contains("3/3")));
            }
            case "weekend-brawl-shop-repeat":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var brawl = new WeekendBrawl(assets, ocr, "unlimited", new(), notices.Enqueue, () => { },
                    () => new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                return await Run(brawl, brawl.Completion, [
                    new(frames + "shop-ready.png", 332, 360, 14),
                    new(frames + "shop-ready.png", 738, 360, 14, Compose: image =>
                    {
                        // One cheap offer remains gold after the first buy; the other three are now grey.
                        foreach (int x in new[] { 239, 438, 839 })
                            Cv2.Rectangle(image, new Rect(x - 6, 229, 58, 64), Scalar.All(128), -1);
                    }),
                    new(frames + "shop-insufficient.png")], false,
                    () => notices.Count(line => line.Contains("已核对购买", StringComparison.Ordinal)) == 2);
            }
            case "weekend-brawl-shop-live-hud":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                const string source = "tests/fixtures/evidence/2026-12-05/weekend-brawl-shop-hud/185-combat-balance.png";
                using var hud = Cv2.ImRead(Path.Combine(repository, source));
                var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var brawl = new WeekendBrawl(assets, ocr, "unlimited", new(), notices.Enqueue, () => { },
                    () => new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                return await Run(brawl, brawl.Completion, [
                    new(frames + "shop-ready.png", 332, 360, 8, Compose: image => LiveHud(image, bought: false)),
                    new(frames + "shop-insufficient.png", Compose: image => LiveHud(image, bought: true))], false,
                    () => notices.Any(line => line.Contains("已核对购买强壮", StringComparison.Ordinal)));

                void LiveHud(Mat image, bool bought)
                {
                    var corner = new Rect(0, 0, 202, 56);
                    using var topLeft = new Mat(image, corner);
                    using var actual = new Mat(hud, corner);
                    actual.CopyTo(topLeft);
                    // Availability follows the gold/grey offer badge, not the displayed wallet.
                    if (!bought) Cv2.Rectangle(image, new Rect(50, 0, 140, 45), Scalar.Black, -1);
                }
            }
            case "weekend-brawl-shop-live-layout":
            {
                const string frame = "tests/fixtures/evidence/2026-12-05/weekend-brawl-live-185/shop-affordable.jpg";
                var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var brawl = new WeekendBrawl(assets, ocr, "unlimited", new(), notices.Enqueue, () => { },
                    () => new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                return await Run(brawl, brawl.Completion, [new(frame, 296, 360, 16),
                    new(frame, Compose: image => Cv2.Rectangle(image, new Rect(186, 235, 50, 54), Scalar.All(128), -1))], false,
                    () => notices.Any(line => line.Contains("已核对购买再生", StringComparison.Ordinal)));
            }
            case "weekend-brawl-shop":
            case "weekend-brawl-shop-mixed":
            case "weekend-brawl-shop-insufficient":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/";
                bool mixed = activity == "weekend-brawl-shop-mixed";
                bool affordable = activity != "weekend-brawl-shop-insufficient";
                var notices = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var brawl = new WeekendBrawl(assets, ocr, "daily", new(), notices.Enqueue, () => { },
                    () => new(2026, 12, 5, 9, 30, 0, TimeSpan.FromHours(8)), models: weekendModels);
                long expires = Qpc.Now + Qpc.Milliseconds(1400);
                return await Run(brawl, brawl.Completion, affordable ? [
                        new(frames + "shop-ready.png", mixed ? 532 : 332, 360, 28,
                            Compose: mixed ? image => Cv2.Rectangle(image, new Rect(241, 242, 43, 44), Scalar.All(128), -1) : null),
                        new(frames + "shop-insufficient.png")]
                        : [new(frames + "shop-insufficient.png")], false,
                    () => affordable ? notices.Any(line => line.Contains(mixed ? "已核对购买冥思" : "已核对购买强壮", StringComparison.Ordinal)) :
                        Qpc.Now >= expires && notices.Any(line => line.Contains("已识别卡片商店", StringComparison.Ordinal)) &&
                        !notices.Any(line => line.Contains("提交购买", StringComparison.Ordinal)));
            }
            case "weekend-oni-onnx":
            {
                if (weekendModels is null) throw new InvalidOperationException("Missing staged Oni ONNX profile.");
                const string frames = "tests/fixtures/evidence/2026-11-29/ocr-static/";
                using var reader = new GameScreenReader(assets, navigation: true, weekendOni: true, weekendModels: weekendModels);
                using var baseline = new GameScreenReader(assets, navigation: true, weekendOni: true);
                using var rgba = new Mat();
                int sequence = 0, positives = 0;
                foreach (string file in new[] { "14-oni-intro.png", "15-oni-levels.png", "17-oni-intro-back.png" })
                {
                    using var image = Cv2.ImRead(Path.Combine(repository, frames + file));
                    if (image.Empty()) throw new InvalidDataException(file);
                    Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
                    reader.SetWeekendFrame(new(++sequence, 1, Qpc.Now));
                    reader.PrepareUprightGray(rgba);
                    baseline.PrepareUprightGray(rgba);
                    foreach (string label in new[] { "intro", "enter", "lobby-title", "lobby-ranks" })
                    {
                        var expected = baseline.Match("weekend-oni/" + label);
                        var observed = reader.Match("weekend-oni/" + label);
                        if (expected is { } p && observed is { } q && Math.Abs(p.X - q.X) <= 2 && Math.Abs(p.Y - q.Y) <= 2)
                            positives++;
                        else if (expected != observed)
                            throw new InvalidOperationException($"Oni ONNX {file}/{label}: expected {expected}, got {observed}.");
                    }
                }
                if (positives == 0) throw new InvalidOperationException("No Oni page positives were exercised.");
                return new { verified = true, activity, backend = weekendModels.Backend, positives };
            }
            case "weekend-oni-entry":
            {
                string root = "tests/fixtures/evidence/2026-11-28/daily-exploration/";
                DateTimeOffset saturday = new(2026, 11, 28, 9, 0, 0, TimeSpan.FromHours(8));
                DateTimeOffset sunday = saturday.AddHours(20);
                if (WeekendOni.IsOpen(saturday.AddTicks(-1)) || !WeekendOni.IsOpen(saturday) ||
                    WeekendOni.IsOpen(sunday.AddTicks(-1)) || !WeekendOni.IsOpen(sunday) ||
                    WeekendOni.IsOpen(saturday.AddDays(2)) ||
                    WeekendOni.IsOpen(saturday.AddHours(14)))
                    throw new InvalidOperationException("讨伐鬼族开放时段判定错误。");
                if (!WeekendOni.CanStart(1, 1, false, false) || !WeekendOni.CanStart(2, 2, false, false) ||
                    WeekendOni.CanStart(3, 3, false, true) || WeekendOni.CanStart(3, 3, true, false) ||
                    !WeekendOni.CanStart(3, 3, true, true) || WeekendOni.CanStart(4, 4, true, true) ||
                    WeekendOni.CanStart(4, 3, true, true))
                    throw new InvalidOperationException("讨伐鬼族星级或受邀队友开战条件错误。");
                using var oni = new WeekendOni(assets, ocr, 2, _ => { }, clock: () => saturday, models: weekendModels);
                return await Run(oni, oni.Completion, [
                    new(root + "081246-oni185-start-home.png", 865, 600),
                    new(root + "081305-oni185-hall.png", 1050, 400, SwipeEnd: new(300, 400)),
                    new(root + "081325-oni185-hall-right.png", 1110, 390, 50),
                    new(root + "081340-oni185-lobby-preopen.png", 1085, 655, 28),
                    new(root + "081355-oni185-intro-dismissed.png", 1100, 653),
                    new(root + "081409-oni185-intro-complete.png")], false);
            }
            case "weekend-oni-combat":
            {
                const string oni = "tests/fixtures/evidence/2026-11-28/oni/";
                const string exploration = "tests/fixtures/evidence/2026-11-28/daily-exploration/";
                using var ground = ReadFrame(oni + "ground-card-link-cooldown.png");
                using var rope = ReadFrame(oni + "rope-card-link-ready.png");
                using var disabledWeapons = ReadFrame("tests/fixtures/runtime/oni/20261128-185-acceptance/walk2-121944751.png");
                using var pendingBags = ReadFrame(exploration + "154355-oni-claim-lobby-0.png");
                using var firstBagClaimed = ReadFrame(exploration + "154742-oni-claim-after-50-0.png");
                using var allBagsClaimed = ReadFrame("tests/fixtures/evidence/2026-11-28/multi-open/oni-claim-0-all.png");
                if (WeekendOniLobby.NextContributionReward(pendingBags) != new ScreenPoint(328, 649) ||
                    WeekendOniLobby.NextContributionReward(firstBagClaimed) != new ScreenPoint(530, 649) ||
                    WeekendOniLobby.NextContributionReward(allBagsClaimed) is not null)
                    throw new InvalidDataException("鬼族贡献奖励未区分可领和已领取的宝袋。");
                if (Enumerable.Range(0, 3).Any(slot => TeamBattleHud.Ready(ground, true, slot) is not null) ||
                    TeamBattleHud.Ready(rope, true, 0) != new ScreenPoint(522, 669) ||
                    TeamBattleHud.Ready(rope, true, 1) != new ScreenPoint(634, 669) ||
                    TeamBattleHud.Ready(rope, true, 2) is not null)
                    throw new InvalidDataException("讨伐鬼族卡牌或连携就绪识别错误。");
                if (TeamBattleHud.Ready(disabledWeapons, true, 6) is not null ||
                    TeamBattleHud.Ready(disabledWeapons, true, 7) is not null)
                    throw new InvalidDataException("带禁用斜杠的鬼族武器不能当成就绪图标。");
                await VerifyBattleTaps();
                using var roster = ReadFrame(exploration + "100550-oni185-one-active-roster-0.png");
                if (BountyRosterPage.Read(default, roster, hasFamilyTab: false)?.Tab != BountyRecruitTab.Friends)
                    throw new InvalidDataException("未识别讨伐鬼族好友邀请列表。");

                var settlements = new List<object>();
                foreach (var (file, x, y) in new[]
                {
                    (oni + "verified-1-star.png", 650, 677),
                    (exploration + "115426-oni185-first-live-battle.png", 640, 542)
                })
                {
                    int wins = 0;
                    using var policy = new WeekendOni(assets, ocr, 2, _ => { }, () => wins++,
                        () => new(2026, 11, 28, 12, 0, 0, TimeSpan.FromHours(8)), models: weekendModels);
                    settlements.Add(await Run(policy, policy.Completion,
                        [new(file, x, y), new(exploration + "113551-oni185-rush-to-room-2.png")], false));
                    if (wins != 0) throw new InvalidDataException("恢复旧结算不能计为新胜利。");
                }
                using var room = new WeekendOni(assets, ocr, 2, _ => { },
                    clock: () => new(2026, 11, 28, 12, 0, 0, TimeSpan.FromHours(8)), models: weekendModels);
                var recovery = await Run(room, room.Completion, [
                    new(oni + "three-star-empty-room.png", 55, 50),
                    new(exploration + "093447-oni185-active-selection.png")], false);
                using var afterRound = new WeekendOni(assets, ocr, 2, _ => { },
                    clock: () => new(2026, 11, 28, 12, 0, 0, TimeSpan.FromHours(8)), models: weekendModels);
                var unreadyGuest = await Run(afterRound, afterRound.Completion, [
                    new("tests/fixtures/evidence/2026-11-28/multi-open/oni-guest-unready-152.png", 55, 50),
                    new(exploration + "093447-oni185-active-selection.png")], false);
                return new { verified = true, readyCardAndLink = true, friendsRoster = true, settlements, recovery, unreadyGuest };

                async Task VerifyBattleTaps()
                {
                    var mock = new MockTouch();
                    using var touch = new TouchLoop(mock);
                    using var battle = new WeekendOniBattle(assets);
                    await touch.Initialized;
                    long seq = 0;
                    for (int i = 0; i < 30 && !mock.Presses.Contains(new ScreenPoint(634, 669)); i++)
                    {
                        if (!battle.Update(Stamp(), rope, touch)) throw new InvalidDataException("未确认鬼族绳索战斗。");
                        await Task.Delay(20);
                    }
                    var actions = mock.Presses.ToArray();
                    if (!actions.Contains(new ScreenPoint(522, 669)) || !actions.Contains(new ScreenPoint(634, 669)) ||
                        actions.Contains(new ScreenPoint(748, 669)) || actions.Contains(new ScreenPoint(1090, 630)) ||
                        actions.Contains(new ScreenPoint(190, 700)) || actions.Contains(new ScreenPoint(380, 628)) ||
                        actions.Contains(new ScreenPoint(900, 628)))
                        throw new InvalidDataException("共用战斗未按就绪的鬼族卡牌、连携和自动跑动状态操作。");
                    battle.Reset(Stamp(), touch);
                    int down = mock.DownCount;
                    await Task.Delay(160);
                    if (mock.DownCount != down || touch.Fault is not null)
                        throw new InvalidDataException("离开鬼族战斗后仍有新点按。");

                    FrameStamp Stamp() => touch.TryStamp(++seq, out var frame) ? frame :
                        throw new InvalidOperationException("未获得鬼族回放帧。");
                }

                Mat ReadFrame(string file)
                {
                    using var image = Cv2.ImRead(Path.Combine(repository, file));
                    return image.CvtColor(ColorConversionCodes.BGR2RGBA);
                }
            }
            case "weekend-oni-reward-priority":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/daily-exploration/";
                using var oni = new WeekendOni(assets, ocr, 2, _ => { },
                    clock: () => new(2026, 11, 29, 9, 30, 0, TimeSpan.FromHours(8)), regionRecruit: true, models: weekendModels);
                return await Run(oni, oni.Completion, [
                    new(frames + "092603-185-oni-contribution-before.png", 328, 649),
                    new(frames + "092615-185-oni-contribution-50-reward.png", 640, 646, 15),
                    new(frames + "092628-185-oni-contribution-50-closed.png", 530, 649),
                    new(frames + "092629-185-oni-contribution-100-reward.png", 640, 646, 15),
                    new(frames + "092631-185-oni-contribution-100-closed.png", 746, 649),
                    new(frames + "092633-185-oni-contribution-150-reward.png", 640, 646, 15),
                    new(frames + "092635-185-oni-contribution-150-closed.png", 965, 649),
                    new(frames + "092636-185-oni-contribution-200-reward.png", 640, 646, 15),
                    new(frames + "092637-185-oni-contribution-all-claimed.png")], false);
            }
            case "creative-workshop":
            {
                const string frames = "tests/fixtures/evidence/2026-11-28/daily-exploration/";
                const string list = frames + "161732-workshop-185-challenge.png";
                const string detail = frames + "162226-workshop-185-first-challenge.png";
                var messages = new List<string>();
                var saturday = new DateTimeOffset(2026, 11, 28, 16, 0, 0, TimeSpan.FromHours(8));
                using var workshop = new CreativeWorkshop(assets, ocr, messages.Add, clock: () => saturday);
                var replay = await Run(workshop, workshop.Completion,
                [
                    new(frames + "161957-workshop-185-task-before.png", 1146, 78),
                    new(list, 415, 660, 15),
                    new(detail, 1178, 682, 15),
                    new("tests/fixtures/evidence/2026-11-29/workshop-course/relay-free.png", 445, 351, WaitSeconds: 2),
                    new(frames + "162956-workshop-185-first-settle.png", 768, 575, 15),
                    new(detail, 660, 600),
                    new(list, 1067, 45),
                    new(frames + "163929-workshop-185-count1.png", 760, 548, SwipeEnd: new(760, 311)),
                    new(frames + "165319-workshop-185-tasks-scroll.png", 1146, 78),
                    new(detail)
                ], false);
                if (!messages.SequenceEqual(["创意工坊单人游玩 0/10。", "创意工坊已选择免费接力，不消耗勾玉。", "创意工坊单人游玩 1/10。"]))
                    throw new InvalidOperationException("未按游戏计数确认本周地图的单人游玩次数。");
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var sequence = new DailySequence(_ => { }, navigation: navigation);
                sequence.Add("后续任务", () => null);
                var recovery = await Run(sequence, sequence.Completion, [new(detail, 660, 600),
                    new("tests/fixtures/evidence/2026-11-29/workshop-course/map-list.png", 57, 45),
                    new(frames + "081246-oni185-start-home.png")], true);
                var temporary = Directory.CreateTempSubdirectory("ninja-workshop-");
                try
                {
                    var progress = new DailyProgress(assets, 0, temporary.FullName);
                    var week = CreativeWorkshop.ChallengeWeek(saturday);
                    progress.ConfirmWorkshopAttempt(week, 9);
                    var restarted = new DailyProgress(assets, 0, temporary.FullName);
                    if (restarted.ReadWorkshopAttempts(week) != 10 || restarted.ReadWorkshopAttempts(week.AddDays(7)) != 0 ||
                        new DailyProgress(assets, 1, temporary.FullName).ReadWorkshopAttempts(week) != 0)
                        throw new InvalidOperationException("工坊应按实例和活动周保存尝试次数。");
                    using var capped = new CreativeWorkshop(assets, ocr, _ => { }, restarted, () => saturday);
                    var limit = await Run(capped, capped.Completion, [new(frames + "161957-workshop-185-task-before.png", 1146, 78),
                        new(list, 57, 45), new(frames + "081246-oni185-start-home.png")], true);
                    if (!capped.CompletionStatus.Contains("等下周轮换", StringComparison.Ordinal))
                        throw new InvalidOperationException("工坊到达尝试上限时不能误记为奖励已领。");
                    return new { verified = true, replay, recovery, limit };
                }
                finally { temporary.Delete(recursive: true); }
            }
            case "workshop-restart":
            {
                const string loss = "tests/fixtures/evidence/2026-12-05/workshop-restart/settlement.png";
                const string other = "tests/fixtures/evidence/2026-12-05/weekend-brawl-152-live/result.png";
                using var source = Cv2.ImRead(Path.Combine(repository, other));
                using var unrelated = source.CvtColor(ColorConversionCodes.BGR2RGBA);
                if (WorkshopCourse.SettlementBack(unrelated) is not null)
                    throw new InvalidOperationException("乱斗结算不应命中工坊的返回按钮。");
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var sequence = new DailySequence(_ => { }, navigation: navigation);
                sequence.Add("后续任务", () => null);
                return await Run(sequence, sequence.Completion, [new(loss, 769, 574), new(other)], false);
            }
            case "workshop-course":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/workshop-course/";
                using var course = new WorkshopCourse();
                using var relay = Rgba("relay-free.png");
                using var floor = Rgba("floor.png");
                using var gap = Rgba("gap-ahead.png");
                if (!WorkshopCourse.RelayVisible(relay) || course.HasCourseControls(relay) ||
                    course.FreeRelay(relay) is not { X: 445 })
                    throw new InvalidOperationException("免费接力页未正确识别。");
                Cv2.Rectangle(relay, new Rect(437, 441, 29, 29), Scalar.Black, -1);
                var other = course.FreeRelay(relay);
                if (other is not { X: 646 }) throw new InvalidOperationException("第一接力位价格不清楚时应选另一免费位。");
                Cv2.Rectangle(relay, new Rect(638, 441, 29, 29), Scalar.Black, -1);
                Cv2.Rectangle(relay, new Rect(842, 441, 29, 29), Scalar.Black, -1);
                if (course.FreeRelay(relay) is not null) throw new InvalidOperationException("未知价格不允许接力。");
                if (!course.HasCourseControls(floor) || course.Gap(floor) is not null ||
                    !course.HasCourseControls(gap) || course.Gap(gap) is not { } beforeLedge)
                    throw new InvalidOperationException("工坊连续地板和断崖识别不符。");
                return new { verified = true, beforeLedge };

                Mat Rgba(string file)
                {
                    using var source = Cv2.ImRead(Path.Combine(repository, frames, file));
                    return source.CvtColor(ColorConversionCodes.BGR2RGBA);
                }
            }
            case "mailbox-empty":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/daily-exploration/";
                const string home = frames + "081427-nov29-152-inbox-closed.png";
                using var mailbox = new MailboxRewards(assets);
                long before = ocr.Submissions;
                var replay = await Run(mailbox, mailbox.Completion,
                    [new(home, 1145, 42), new(frames + "081405-nov29-152-inbox.png", 1168, 93), new(home)], true);
                if (!mailbox.CompletionStatus.Contains("没有可领取", StringComparison.Ordinal))
                    throw new InvalidOperationException("空邮件不能报告已领取。");
                if (ocr.Submissions != before) throw new InvalidOperationException("已知的空邮箱画面不应调用 OCR。");
                return new { verified = true, replay };
            }
            case "mailbox-attachment":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/daily-exploration/";
                using var mailbox = new MailboxRewards(assets);
                var replay = await Run(mailbox, mailbox.Completion,
                    [new(frames + "083718-nov29-185-inbox-details.png", 1066, 595, 12),
                     new(frames + "083745-nov29-185-inbox-reward.png", 640, 645, 13),
                     new(frames + "083808-nov29-185-inbox-claimed.png", 323, 630, 11),
                     new(frames + "083809-nov29-185-inbox-bulk-checked.png", 1168, 93),
                     new(frames + "083645-nov29-185-mail-ready.png")], true);
                if (mailbox.CompletionStatus != "邮件奖励已领取。")
                    throw new InvalidOperationException("附件需要有领取回执。");
                return new { verified = true, replay };
            }
            case "regional-chat-image-entry":
            {
                var directory = Directory.CreateTempSubdirectory("ninja-region-entry-");
                try
                {
                    var progress = new DailyProgress(assets, 0, directory.FullName);
                    using var regional = new RegionalBoss(assets, progress);
                    long before = ocr.Submissions;
                    var replay = await Run(regional, regional.Completion, [
                        new("tests/fixtures/evidence/2026-11-29/daily-exploration/115945-perf-baseline-152.png", 50, 444, 12),
                        new("tests/fixtures/experiments/2026-11-27/regional-boss-listening/live-region-listening.png")], false);
                    if (ocr.Submissions != before) throw new InvalidOperationException("已知的主页聊天入口不应调用 OCR。");
                    return new { verified = true, replay };
                }
                finally { directory.Delete(recursive: true); }
            }
            case "bounty-alt-pair":
                return await VerifyBountyAltPair(repository, assets, ocr);
            case "bounty-alt-four-rounds":
            {
                const string session = "tests/fixtures/experiments/2026-11-30/bounty-alt-final-pair/";
                const string morning = "tests/fixtures/experiments/2026-11-30/bounty-alt-live/";
                const string dailyBoard = morning + "185-08-06-51.png";
                const string panel = session + "185-08-18-02.png";
                const string hub = morning + "185-08-06-45.png";
                string target = File.ReadLines(Path.Combine(repository,
                    "tests/fixtures/experiments/2026-11-29/bounty-alt-invite/accounts.txt")).First();
                var messages = new List<string>();
                using var flow = new DailyBounty(assets, ocr, 'A', null, activeInvite: true, passiveInvite: true,
                    status: messages.Add, altName: target);
                var steps = new List<ReplayStep>
                {
                    new(hub, 155, 675), new(panel, 1025, 155), new(hub, 360, 400),
                    new(dailyBoard, 380, 172), new(session + "185-free-already.png", 810, 170)
                };
                for (int round = 0; round < 4; round++)
                {
                    if (round > 0)
                    {
                        steps.Add(new(dailyBoard, 330, 670));
                        steps.Add(new(panel, 1025, 155));
                    }
                    steps.AddRange([
                        new(dailyBoard, 875, 670),
                        new(session + "185-08-18-10.png", 640, 338, 20),
                        new(morning + "185-08-07-03.png", 1211, 133, 16),
                        new(session + "185-08-18-23.png", 1110, 663, 16),
                        new(session + "185-08-19-33.png", 649, 677, 20)]);
                }
                steps.Add(new(dailyBoard, Compose: image => image.SetTo(Scalar.Black)));
                var replay = await Run(flow, flow.Completion, steps.ToArray(), false);
                if (messages.Count(message => message.Contains("已向指定小号发送悬赏组队邀请", StringComparison.Ordinal)) != 4)
                    throw new InvalidOperationException("每局必须重新邀请指定小号。");
                return new { verified = true, pairedRounds = 4, replay };
            }
            case "family-boss-courtyard-entry":
            {
                const string liveCourtyard = "tests/fixtures/experiments/2026-11-29/family-war-live/";
                foreach (string courtyard in (string[])[liveCourtyard + "152-19-59-52-277.png", liveCourtyard + "152-19-59-56-278.png",
                    "tests/fixtures/evidence/2026-11-29/ocr-static/03-courtyard.png"])
                {
                    using var familyBoss = new FamilyBoss(assets, ocr, false, _ => { });
                    long before = ocr.Submissions;
                    await Run(familyBoss, familyBoss.Completion,
                        [new(courtyard, 230, 162, 15), new(courtyard, Compose: image => image.SetTo(Scalar.Black))], false);
                    if (ocr.Submissions != before)
                        throw new InvalidOperationException("家族院子的首领入口不应调用 OCR。");
                }
                return new { verified = true, frames = 3 };
            }
            case "family-boss-152-abyss-recovery":
            {
                const string frames = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/";
                const string misrouted = frames + "152-opened-abyss.png", lantern = frames + "152-courtyard-lantern.png";
                var messages = new List<string>();
                using var familyBoss = new FamilyBoss(assets, ocr, false, messages.Add);
                var route = await Run(familyBoss, familyBoss.Completion,
                    [new(misrouted, 52, 56), new(lantern, 212, 168, 14), new(misrouted, Compose: image => image.SetTo(Scalar.Black))], false);
                if (!messages.Any(message => message.Contains("误入深渊")) ||
                    !messages.Any(message => message.Contains("庭院首领入口")))
                    throw new InvalidOperationException("152 必须从深渊返回，再点击同一帧确认的首领灯笼。");

                using var blocked = new FamilyBoss(assets, ocr, false, _ => { });
                long before = ocr.Submissions;
                var noPortalTap = await Run(blocked, blocked.Completion,
                    [new(lantern, Compose: image => Cv2.Rectangle(image, new Rect(146, 114, 135, 119), Scalar.Black, -1))], false,
                    () => ocr.Submissions >= before + 3, finalTimeoutSeconds: 7);
                return new { verified = true, route, noPortalTap };
            }
            case "family-boss-warm-recheck":
            {
                const string frames = "tests/fixtures/experiments/2026-11-30/family-boss-recheck/";
                const string home = frames + "185-current.png";
                const string board = frames + "before-10-27-34-5800.png";
                const string exitCourtyard = frames + "before-10-27-30-0900.png";
                var results = new List<object>();
                foreach (string lantern in (string[])["before-10-27-32-0700.png", "before-10-27-33-8100.png",
                    "repeat-1-10-29-31-0100.png"])
                {
                    using var familyBoss = new FamilyBoss(assets, ocr, false, _ => { });
                    long before = ocr.Submissions;
                    results.Add(await Run(familyBoss, familyBoss.Completion,
                        [new(home, 1010, 450), new(frames + lantern, 222, 168, 17),
                            new(board, 65, 40), new(exitCourtyard, 90, 65), new(home)], true));
                    if (familyBoss.WeeklyRecheckAt is null || ocr.Submissions != before)
                        throw new InvalidOperationException("185 的已知家族首领入口和复查退出不应依赖 OCR。");
                }
                return new { verified = true, results };
            }
            case "family-boss-152-slow-load":
            {
                const string frames = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/";
                var device = new MockTouch();
                using var touch = new TouchLoop(device);
                await touch.Initialized;
                long elapsed = 0, sequence = 0;
                var messages = new List<string>();
                using var boss = new FamilyBoss(assets, ocr, false, messages.Add, () => Qpc.Now + elapsed);
                using var room = Cv2.ImRead(Path.Combine(repository, frames + "152-room-ready.png"));
                using var loading = Cv2.ImRead(Path.Combine(repository, frames + "152-loading.png"));
                byte[] ready = SimulationReplay.ToCapture(room), awaiting = SimulationReplay.ToCapture(loading);
                long by = Qpc.Now + Qpc.Milliseconds(6_000);
                while (device.UpCount == 0 && Qpc.Now < by)
                {
                    Feed(ready);
                    await Task.Delay(30);
                }
                if (device.Presses.Count != 1 || device.LastPoint is not { X: > 1020, Y: > 630 } ||
                    !messages.Any(message => message.Contains("已提交出发")))
                    throw new InvalidOperationException("必须从实拍等队页提交出发，再等待慢载入。");
                elapsed = Qpc.Milliseconds(54_000);
                Feed(awaiting);
                if (device.DownCount != 1 || boss.Completion.IsCompleted)
                    throw new InvalidOperationException("载入页既不能乱点，也不能记作家族首领完成。");
                elapsed = Qpc.Milliseconds(98_000);
                try { Feed(awaiting); }
                catch (TimeoutException) { return new { verified = true, activity }; }
                throw new InvalidOperationException("出发后未开始战斗的等待必须有上限。");

                void Feed(byte[] frame)
                {
                    if (!touch.TryStamp(++sequence, out var stamp)) throw new InvalidOperationException("Replay paused.");
                    boss.Recognize(stamp, frame);
                    boss.Decide(stamp, touch);
                }
            }
            case "family-boss-152-hard-locked":
            {
                const string locked = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-hard-locked.png";
                using var familyBoss = new FamilyBoss(assets, ocr, false, _ => { });
                var route = await Run(familyBoss, familyBoss.Completion,
                    [new(locked, 60, 630, 12), new(locked, 65, 40, 10),
                     new(locked, Compose: image => image.SetTo(Scalar.Black))], false);
                if (familyBoss.WeeklyRecheckAt is not null)
                    throw new InvalidOperationException("困难解锁条件未达到，不是本周建队机会用完。");
                return new { verified = true, route };
            }
            case "family-boss-stall-recovery":
            {
                const string blocked = "tests/fixtures/experiments/2026-11-30/dual-stall/";
                const string courtyard = "tests/fixtures/experiments/2026-11-29/family-war-live/152-19-59-56-278.png";
                const string home = "tests/fixtures/evidence/2026-11-29/ocr-static/37-home.png";
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var daily = new DailySequence(_ => { }, navigation: navigation);
                daily.Add("A级悬赏", () =>
                {
                    var done = new CompletedWeekendProbe();
                    return new(done, done, Task.CompletedTask, () => { });
                });
                var handoff = await Run(daily, daily.Completion,
                    [new(blocked + "152-initial.png", 649, 677, 10),
                        new(blocked + "185-initial.png", 65, 40, 10), new(courtyard, 90, 65), new(home)], true);
                using var boss = new FamilyBoss(assets, ocr, false, _ => { });
                var weekly = await Run(boss, boss.Completion,
                    [new(blocked + "185-initial.png", 65, 40, 10), new(courtyard, 90, 65), new(home)], true);
                if (boss.WeeklyRecheckAt is null)
                    throw new InvalidDataException("已完成首领击杀的页面必须结束本周检查。");
                return new { verified = true, handoff, weekly };
            }
            case "family-boss-claim":
            {
                const string reward = "tests/fixtures/experiments/2026-11-29/family-boss-stall/01-live.png";
                using var familyBoss = new FamilyBoss(assets, ocr, false, _ => { });
                return await Run(familyBoss, familyBoss.Completion,
                    [new(reward, 608, 594, 12), new(reward, Compose: image => image.SetTo(Scalar.Black))], false);
            }
            case "warm-snow-safe-room":
            {
                const string frames = "tests/fixtures/warm-snow/";
                Func<string, Action<string>, bool, IActivity> factory = WarmSnowDaily.Create;
                using var file = LoadPlugin("warm_snow", ref factory);
                using var snow = factory(assets, _ => { }, true);
                var replay = await Run(snow, snow.Completion, [
                    new(frames + "rest-statue-stairs-171651.png", 915, 472, WaitSeconds: 5, ExpireFirstPress: true),
                    new(frames + "boss-portal-144608221.png", 753, 366, WaitSeconds: 5),
                    new("tests/fixtures/evidence/2026-12-10/season-update/185-chapter-boss-confirm.png", 639, 465),
                    new(frames + "boss-portal-023450-trigger.png", 753, 366, WaitSeconds: 5),
                    new("tests/fixtures/evidence/2026-12-10/season-update/185-chapter-boss-confirm.png", 639, 465),
                    new(frames + "084423-0844-snow185-inprogress.png", 922, 453),
                    new(frames + "135737-185-v20-same-run-confirm.png", 922, 453),
                    new(frames + "091624-0916-auto-relic-equipped.png", 1117, 438),
                    new(frames + "091701-0917-right-edge-check.png", 892, 438),
                    new(frames + "124002-1240-watch-1.png", 936, 476),
                    new(frames + "124114-1241-185-close-final-modal-for-handoff.png", 936, 476),
                    new(frames + "152-merchant.jpg")], false);
                return new { verified = true, version = ActivityPlugins.VersionOf(factory), replay };
            }
            case "family-boss-roster":
            {
                const string frames = "tests/fixtures/evidence/2026-12-13/family-boss-152/";
                var messages = new List<string>();
                Func<string, OcrQueue, bool, Action<string>, IFamilyBossActivity> factory = FamilyBoss.Create;
                using var file = LoadPlugin("family-boss", ref factory);
                using var boss = factory(assets, ocr, false, messages.Add);
                long before = ocr.Submissions;
                // A clipped seventh invite covers the bottom edge. Rows three and four are in battle.
                var replay = await Run(boss, boss.Completion, [
                    new(frames + "waiting.png", 387, 338),
                    new(frames + "members.jpg", 1211, 133, ExpireFirstPress: true),
                    new(frames + "members-next.jpg", 1211, 232),
                    new(frames + "members.jpg", 1211, 530),
                    new(frames + "members-next.jpg", 750, 350),
                    // Four players in a five-player room. Resume with the fourth distinct invite.
                    new("tests/fixtures/evidence/2026-12-15/family-boss-1/141328353.png", 1145, 338, WaitSeconds: 6),
                    new(frames + "members.jpg", 1211, 629),
                    new(frames + "members-next.jpg", 750, 350),
                    new(frames + "waiting.png")], false);
                int confirmed = messages.Count(message => message.Contains("已向在线族员发送", StringComparison.Ordinal));
                if (confirmed != 4 || boss.WeeklyRecheckAt is not null || ocr.Submissions != before)
                    throw new InvalidOperationException($"Expected four acknowledged invites without OCR, got {confirmed}.");
                // A green departure button takes precedence even when empty slots are visible.
                var departure = await Run(boss, boss.Completion, [
                    new("tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-room-ready.png", 1108, 664, 15),
                    new(frames + "waiting.png")], false);
                if (!messages.Any(message => message.Contains("已提交出发", StringComparison.Ordinal)))
                    throw new InvalidOperationException("The captain did not start a ready room.");
                return new { verified = true, version = ActivityPlugins.VersionOf(factory), confirmed, replay, departure };
            }
            case "family-boss-create":
            {
                const string frames = "tests/fixtures/evidence/2026-11-29/daily-exploration/";
                var messages = new List<string>();
                using var familyBoss = new FamilyBoss(assets, ocr, false, messages.Add);
                var replay = await Run(familyBoss, familyBoss.Completion,
                [new(frames + "081427-nov29-152-inbox-closed.png", 1010, 450),
                    new(frames + "081442-nov29-152-family-home.png", 1175, 365),
                    new(frames + "081627-nov29-152-family-boss-back.png", 215, 163, 15),
                    new(frames + "081639-nov29-152-family-boss-page.png", 474, 599, 17),
                    new(frames + "081653-nov29-152-family-boss-room.png", 387, 338, 20),
                    new(frames + "081735-nov29-152-family-boss-roster.png", 1210, 233, 16),
                    new(frames + "081735-nov29-152-family-boss-roster.png", 1210, 333, 16),
                    new(frames + "081735-nov29-152-family-boss-roster.png", 1210, 432, 16),
                    new(frames + "081735-nov29-152-family-boss-roster.png", 750, 350, 16),
                    new(frames + "081843-nov29-152-family-boss-roster-closed.png")], false);
                if (!messages.Any(message => message.Contains("已创建队伍", StringComparison.Ordinal)) ||
                    messages.Count(message => message.Contains("已向在线族员发送", StringComparison.Ordinal)) != 3 || familyBoss.WeeklyRecheckAt is not null)
                    throw new InvalidOperationException("建立房间不能记作成功结算。");
                using var waiting = new FamilyBoss(assets, ocr, true, _ => { });
                long before = ocr.Submissions;
                await Run(waiting, waiting.Completion, [new(frames + "081653-nov29-152-family-boss-room.png")], false);
                if (ocr.Submissions != before)
                    throw new InvalidOperationException("家族首领已知等队画面不应提交 OCR。");
                return new { verified = true, replay };
            }
            case "family-war-empty-formation":
            {
                const string battleFrames = "tests/fixtures/experiments/2026-11-29/family-war-live/";
                (string Name, int Y)[] preparations = [("152-20-07-43-888.png", 338), ("152-20-20-15-119.png", 439)];
                foreach (var (name, y) in preparations)
                {
                    var messages = new List<string>();
                    using var family = new FamilyWarActivity(assets, ocr, false, true, messages.Add);
                    string prepared = battleFrames + name;
                    long before = ocr.Submissions;
                    await Run(family, family.Completion,
                        [new(prepared, 640, y, 10), new(prepared, Compose: image => image.SetTo(Scalar.Black))], false);
                    if (ocr.Submissions != before ||
                        !messages.Any(message => message.Contains("检查空战场的人选锁定倒计时", StringComparison.Ordinal)))
                        throw new InvalidOperationException("识别空战场入口不应等待 OCR。");
                }
                return new { verified = true, frames = 2 };
            }
            case "family-war-152-shortcut":
            {
                const string frames = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/";
                const string opened = frames + "152-opened-abyss.png", courtyard = frames + "152-courtyard-lantern.png", home = frames + "152-home.png";
                using var family = new FamilyWarActivity(assets, ocr, true, true, _ => { });
                return await Run(family, family.Completion,
                    [new(opened, 52, 56), new(courtyard, 90, 65), new(home, 141, 453, 18),
                     new(home, Compose: image => image.SetTo(Scalar.Black))], false);
            }
            case "family-war-152-team-settlement":
            {
                const string frames = "tests/fixtures/evidence/2026-12-06/family-war-152-live/";
                var notes = new List<string>();
                using var family = new FamilyWarActivity(assets, ocr, true, false, notes.Add);
                return await Run(family, family.Completion,
                    [new(frames + "team-join.png", 876, 674, 20), new(frames + "team-relay.png", 640, 702, 10),
                     new(frames + "team-result.png", 640, 642, 10), new(frames + "team-submitted.png", 53, 48, 10),
                     new(frames + "team-result.png", Compose: image => image.SetTo(Scalar.Black))], false,
                    () => notes.Any(message => message.Contains("成绩提交，本轮 1/6")));
            }
            case "family-war-152-enemy-win-scroll":
            {
                const string frame = "tests/fixtures/evidence/2026-12-13/family-war-152-loading/202900.jpg";
                using var family = new FamilyWarActivity(assets, ocr, true, false, _ => { });
                return await Run(family, family.Completion,
                    [new(frame, 989, 607, 8, SwipeEnd: new(989, 260)), new(frame)], false);
            }
            case "family-war-152-top-scroll":
            {
                const string frames = "tests/fixtures/evidence/2026-12-06/family-war-152-live/";
                using var family = new FamilyWarActivity(assets, ocr, true, false, _ => { });
                long before = ocr.Submissions;
                return await Run(family, family.Completion,
                    [new(frames + "top-score.png", 985, 520, SwipeEnd: new(985, 165)), new(frames + "battle-running.png")],
                    false, () => ocr.Submissions >= before + 4, finalTimeoutSeconds: 8);
            }
            case "family-war-152-head-decision":
            {
                const string decision = "tests/fixtures/evidence/2026-12-06/family-war-152-live/head-decision.png";
                using var family = new FamilyWarActivity(assets, ocr, true, true, _ => { });
                long before = ocr.Submissions;
                return await Run(family, family.Completion, [new(decision)], false,
                    () => family.CaptureMode == CaptureContext.Combat && ocr.Submissions >= before + 3, finalTimeoutSeconds: 8);
            }
            case "family-war-152-final-score-scroll":
            {
                const string frames = "tests/fixtures/evidence/2026-12-06/family-war-152-live/";
                using var family = new FamilyWarActivity(assets, ocr, true, false, _ => { });
                return await Run(family, family.Completion,
                    [new(frames + "final-score.png", 985, 520, SwipeEnd: new(985, 165)),
                     new(frames + "battle-running.png")], false);
            }
            case "family-war-152-head-defeat":
            {
                const string defeat = "tests/fixtures/evidence/2026-12-06/family-war-152-live/head-defeat.png";
                var messages = new List<string>();
                using var family = new FamilyWarActivity(assets, ocr, true, true, messages.Add);
                return await Run(family, family.Completion,
                    [new(defeat, 640, 642), new(defeat, Compose: image => image.SetTo(Scalar.Black))], false,
                    () => messages.Any(message => message.Contains("补位战场结算")));
            }
            case "family-war-last-five-seconds":
            {
                const string battle = "tests/fixtures/experiments/2026-11-29/family-war-live/";
                using var war = new FamilyWarScreen(assets);
                using var rgba = new Mat();
                (string Time, bool Eligible)[] clocks =
                [
                    ("46-712", false), ("47-651", false), ("48-548", false), ("49-445", false),
                    ("50-406", false), ("51-323", false), ("52-250", false), ("53-153", false),
                    ("54-028", false), ("54-899", true), ("55-760", true), ("56-695", true),
                    ("57-558", true), ("58-423", false), ("59-340", false)
                ];
                foreach (var (time, eligible) in clocks)
                {
                    using var bgr = Cv2.ImRead(Path.Combine(repository, battle + $"152-lock-20-34-{time}.png"));
                    Cv2.CvtColor(bgr, rgba, ColorConversionCodes.BGR2RGBA);
                    if (war.ReadList(rgba) || (war.FillVacancy(3) is not null) != eligible)
                        throw new InvalidOperationException($"Unexpected fill eligibility at {time}.");
                }

                const string prepare = battle + "152-20-07-43-888.png";
                const string five = battle + "152-lock-20-34-54-899.png";
                var messages = new List<string>();
                using var activityReplay = new FamilyWarActivity(assets, ocr, false, true, messages.Add);
                long before = ocr.Submissions;
                await Run(activityReplay, activityReplay.Completion,
                    [new(prepare, 640, 338, 10), new(five, 113, 440, 8), new(five)], false);
                if (ocr.Submissions != before ||
                    messages.Count(message => message.Contains("最后 5 秒检测到我方无人", StringComparison.Ordinal)) != 1)
                    throw new InvalidOperationException("补位必须在当前帧确认仍然全空且只点击一次。");
                return new { verified = true, frames = clocks.Length };
            }
            case "family-war-resume-team-result":
            {
                const string score = "tests/fixtures/experiments/2026-11-29/family-war-live/152-20-47-03-434.png";
                using var resumed = new FamilyWarActivity(assets, ocr, true, true, _ => { });
                return await Run(resumed, resumed.Completion,
                    [new(score, 640, 642, 10), new(score, Compose: image => image.SetTo(Scalar.Black))], false);
            }
            case "family-war-resume-chest":
            {
                const string chestModal = "tests/fixtures/experiments/2026-11-29/family-war-live/152-20-53-47-346.png";
                using var resumed = new FamilyWarActivity(assets, ocr, true, true, _ => { });
                return await Run(resumed, resumed.Completion,
                    [new(chestModal, 640, 645, 12), new(chestModal, Compose: image => image.SetTo(Scalar.Black))], false);
            }
            case "family-war-wait-for-battle":
            {
                const string preparing = "tests/fixtures/experiments/2026-11-29/family-war-live/152-20-07-43-888.png";
                using var family = new FamilyWarActivity(assets, ocr, true, false, _ => { });
                long before = ocr.Submissions;
                // Wait for repeated checks on a real screen with two preparing battles and a down hint.
                return await Run(family, family.Completion, [new(preparing)], false,
                    () => ocr.Submissions >= before + 3, finalTimeoutSeconds: 8);
            }
            case "family-war-next-battle":
            {
                const string preparing = "tests/fixtures/experiments/2026-11-29/family-war-live/152-20-07-43-888.png";
                using var family = new FamilyWarActivity(assets, ocr, true, false, _ => { });
                // Keep the actual list and lower hint, but remove the two preparation counters.
                long before = ocr.Submissions;
                return await Run(family, family.Completion,
                    [new(preparing, 989, 607, SwipeEnd: new(989, 260), Compose: WithoutCounters),
                     new(preparing, Compose: WithoutCounters)], false,
                    () => ocr.Submissions >= before + 4, finalTimeoutSeconds: 8);

                static void WithoutCounters(Mat image)
                {
                    Cv2.Rectangle(image, new Rect(448, 94, 391, 47), new Scalar(36, 142, 107), -1);
                    Cv2.Rectangle(image, new Rect(448, 494, 391, 47), new Scalar(36, 142, 107), -1);
                }
            }
            case "family-war-return-for-upper-chest":
            {
                const string battle = "tests/fixtures/experiments/2026-11-29/family-war-live/";
                const string lower = battle + "152-20-20-45-959.png", preparing = battle + "152-20-07-43-888.png";
                const string reward = battle + "152-20-53-47-346.png";
                using var family = new FamilyWarActivity(assets, ocr, true, false, _ => { });
                using var timer = Cv2.ImRead(Path.Combine(assets, "family-war", "remaining.png"));
                long before = ocr.Submissions;
                // Reproduce a lower chest while an earlier battle is still pending. Its hint can clear during the popup.
                return await Run(family, family.Completion,
                    [new(lower, 341, 433, Compose: AddChest), new(reward, 640, 645, 12),
                     new(lower, 989, 260, WaitSeconds: 6, SwipeEnd: new(989, 607), Compose: RemoveUpperHint),
                     new(preparing)], false, () => ocr.Submissions >= before + 5, finalTimeoutSeconds: 8);

                void AddChest(Mat image)
                {
                    using var area = new Mat(image, new Rect(285, 420, timer.Width, timer.Height));
                    timer.CopyTo(area);
                    image.Set(442, 406, new Vec3b(38, 175, 235));
                }

                static void RemoveUpperHint(Mat image) =>
                    Cv2.Rectangle(image, new Rect(820, 18, 287, 83), new Scalar(70, 59, 57), -1);
            }
            case "family-war-no-relay":
            {
                // Construct the dungeon relay title and the free zero glyph in the first slot.
                using var rgba = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
                Cv2.Rectangle(rgba, new Rect(506, 48, 267, 47), new Scalar(100, 245, 70, 255), -1);
                Cv2.Ellipse(rgba, new Point(453, 455), new Size(8, 10), 0, 0, 360, Scalar.White, 2);
                using var vision = new AbyssVision(new BountyBattleReader(assets));
                if (vision.Read(default, rgba, inRound: true) is not { Phase: AbyssPhase.Relay, FreeRelay: not null } ||
                    vision.Read(default, rgba, inRound: true, allowRelay: false) is not { Phase: AbyssPhase.Relay, FreeRelay: null })
                    throw new InvalidOperationException("家族战不应使用家族副本中可用的免费接力位。");
                return new { verified = true, activity };
            }
            case "family-war":
            {
                const string frames = "tests/fixtures/evidence/2026-11-28/daily-exploration/";
                var messages = new List<string>();
                using var family = new FamilyWarActivity(assets, ocr, true, false, messages.Add);
                var replay = await Run(family, family.Completion,
                [
                    new(frames + "200142-family-war-152-field.png", 640, 493, 12),
                    new(frames + "204625-family-war-152-team-join.png", 878, 675, 18),
                    new(frames + "204708-family-war-152-team-result.png", 640, 642, 10),
                    new(frames + "204826-family-war-152-after-submit.png", 53, 48, 12),
                    new(frames + "204907-family-war-152-participation-open.png", 193, 643, 10),
                    new(frames + "204930-family-war-152-participation-reward.png", 640, 645, 16),
                    new(frames + "202303-family-war-152-scroll-live.png", 344, 402, 8),
                    new(frames + "201408-family-war-152-team-chest.png", 640, 645, 16),
                    new(frames + "204953-family-war-152-participation-claimed.png", 989, 607, 8, SwipeEnd: new(989, 260)),
                    new(frames + "211200-family-war-152-war-end.png", 690, 473, 18),
                    new(frames + "211313-family-war-152-war-end-reward.png", 640, 645, 16),
                    new(frames + "211357-family-war-152-war-end-claimed.png", 989, 607, 8, SwipeEnd: new(989, 260)),
                    new(frames + "211407-family-war-152-after-end-scroll-8.png", 344, 578, 13),
                    new(frames + "211608-family-war-152-final-battle-chest.png", 640, 645, 16),
                    new(frames + "211726-family-war-152-final-battle-claimed.png", 65, 53, 9),
                    new(frames + "204708-family-war-152-team-result.png")
                ], false);
                if (!messages.Any(message => message.Contains("团队战成绩提交", StringComparison.Ordinal)) ||
                    !messages.Any(message => message.Contains("领取参与箱子", StringComparison.Ordinal)) ||
                    messages.Count(message => message.Contains("领取战场箱子", StringComparison.Ordinal)) != 2 ||
                    !messages.Any(message => message.Contains("领取结束箱子", StringComparison.Ordinal)) ||
                    !family.CompletionStatus.Contains("家族战已结束", StringComparison.Ordinal))
                    throw new InvalidOperationException("家族战结果及奖励必须由实拍画面确认。");
                return new { verified = true, replay };
            }
            case "village-reward-tooltip":
            {
                using var village = new VillageSweep(assets, ocr, () => null);
                return await Run(village, village.Completion, [
                    new("tests/fixtures/evidence/2026-11-28/multi-open/village-reward-tooltip-152.png", 1000, 90),
                    new("tests/fixtures/evidence/2026-11-28/daily-exploration/180659-village-152-tooltip-dismissed.png")
                ], true);
            }
            case "squad-ten-clipped":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-squad/";
                var memory = new BountySquadMemory();
                using var selection = new SquadReplayPolicy(10, assets, ocr, memory, fromHome: true);
                var replay = await Run(selection, selection.Completion, [new(frames + "list-ten.png", 825, 612),
                    new(frames + "ten-using-clipped.jpg", 45, 35), new(SquadHome)], true);
                if (memory.Squad != 10) throw new InvalidOperationException("The clipped preview did not confirm squad 10.");
                return replay;
            }
            case "squad-ten-equip-hidden":
            {
                const string frames = "tests/fixtures/evidence/2026-12-05/weekend-brawl-squad/";
                ReplayStep[] equip = [new(frames + "list-ten.png", 825, 612),
                    new(frames + "ten-preview-live.png", 1135, 680), new(frames + "ten-confirm-live.png", 810, 530)];
                var toast = await Check([.. equip, new(frames + "ten-equipped-toast.png", 45, 35), new(SquadHome)]);
                var scroll = await Check([.. equip, new(frames + "ten-active-offscreen.png", 125, 522,
                    SwipeEnd: new(125, 275)), new(frames + "ten-using-clipped.jpg", 45, 35), new(SquadHome)]);
                return new { verified = true, toast, scroll };

                async Task<object> Check(ReplayStep[] route)
                {
                    var memory = new BountySquadMemory();
                    using var selection = new SquadReplayPolicy(10, assets, ocr, memory, fromHome: true);
                    using var guard = new PresetConfirmation(ocr, selection, systemAssets: assets);
                    var replay = await Run(guard, selection.Completion, route, true);
                    if (memory.Squad != 10) throw new InvalidOperationException("The hidden preview did not confirm squad 10.");
                    return replay;
                }
            }
            case "squad-before-activity":
                return await VerifySquadPreflight(repository, assets, ocr);
            case "bounty-squad":
            {
                var buttons = VerifySquadButtons(repository);
                var invalidation = await VerifySquadInvalidation(repository, ocr);
                var cases = new List<object>();
                foreach (var item in SquadCases())
                {
                    var memory = new BountySquadMemory();
                    using var selection = new SquadReplayPolicy(item.Squad, assets, ocr, memory, item.FromHome);
                    using var guard = new PresetConfirmation(ocr, selection, systemAssets: assets);
                    Task completion = item.Missing ? MissingSquad(selection.Completion, item.Squad) : selection.Completion;
                    object result;
                    try { result = await Run(guard, completion, item.Steps, true); }
                    catch (Exception error) { throw new InvalidOperationException($"Squad replay {item.Name} failed.", error); }
                    if (selection.Selection.Confirmed != (item.Squad != 0 && !item.Missing))
                        throw new InvalidOperationException($"Incorrect squad confirmation for {item.Name}.");
                    var remembered = item.Squad != 0 && !item.Missing
                        ? VerifySquadMemory(item.Squad, selection.Selection, memory, ocr) : null;
                    cases.Add(new { item.Name, item.Squad, result, remembered });
                }
                return new { verified = true, buttons, invalidation, cases };
            }
            case "battle-pass":
            {
                const string pass = "tests/fixtures/evidence/2026-11-24/battle-pass/";
                const string dailyClaimed = "tests/fixtures/evidence/2026-11-24/daily-exploration/141844-battle-pass-152-daily-confirm.png";
                using var rewards = new BattlePassRewards(assets, ocr);
                var replay = await Run(rewards, rewards.Completion, [
                    new(pass + "152-before.png", 53, 198), new(pass + "intro.png", 653, 621),
                    new(pass + "levels-pending.png", 1148, 92), new(pass + "daily-pending.png", 1173, 612),
                    new(pass + "daily-reward.png", 640, 644), new(dailyClaimed, 924, 92),
                    new(pass + "monthly-pending.png", 1131, 485, 20),
                    new(pass + "monthly-claimed.png", 806, 643, SwipeEnd: new(806, 309)),
                    new(pass + "monthly-claimed.png", 697, 92),
                    new(pass + "levels-pending.png", 646, 654), new(pass + "level-reward.png", 398, 639),
                    new(pass + "levels-pending.png", 61, 53, Compose: image =>
                    {
                        Fill(image, new(700, 624, 36, 21), new Scalar(120, 90, 36));
                        Fill(image, new(1026, 56, 12, 13), new Scalar(120, 90, 36));
                    }), new(pass + "152-before.png")
                ], true);
                if (rewards.CompletionStatus != "战令经验和奖励已领取。")
                    throw new InvalidOperationException("应分别确认试炼经验和等级奖励。");
                return replay;

                static void Fill(Mat image, Rect bounds, Scalar color) => Cv2.Rectangle(image, bounds, color, -1);
            }
            case "battle-pass-stale-daily-badge":
            {
                const string pass = "tests/fixtures/evidence/2026-11-24/battle-pass/";
                const string claimed = "tests/fixtures/evidence/2026-11-24/daily-exploration/141844-battle-pass-152-daily-confirm.png";
                using var rewards = new BattlePassRewards(assets, ocr);
                return await Run(rewards, rewards.Completion, [
                    new("tests/fixtures/evidence/2026-11-27/battle-pass/152-upgrade-offer.png", 1100, 42),
                    new(claimed, 697, 92, Compose: frame =>
                    {
                        // Simulate the daily notification badge lingering after the last claim.
                        using var source = Cv2.ImRead(Path.Combine(repository, pass + "daily-pending.png"));
                        using var badge = new Mat(source, new Rect(1250, 55, 16, 16));
                        using var target = new Mat(frame, new Rect(1250, 55, 16, 16));
                        badge.CopyTo(target);
                        ClearBadge(frame, new Rect(1026, 57, 10, 10));
                    }),
                    new(pass + "levels-pending.png", 61, 53, Compose: frame =>
                    {
                        ClearBadge(frame, new Rect(1252, 57, 10, 10));
                        ClearBadge(frame, new Rect(1026, 57, 10, 10));
                        ClearBadge(frame, new Rect(700, 624, 36, 21));
                    }),
                    new(pass + "152-before.png")
                ], true);

                static void ClearBadge(Mat frame, Rect bounds)
                {
                    using var badge = new Mat(frame, bounds);
                    badge.SetTo(new Scalar(120, 90, 36));
                }
            }
            case "village-one-rice":
            {
                const string sample = "tests/fixtures/evidence/2026-11-24/daily-152/formal/102425.536.png";
                using var image = Cv2.ImRead(Path.Combine(repository, sample));
                using var wallet = new Mat();
                Cv2.CvtColor(image, wallet, ColorConversionCodes.BGR2BGRA);
                if (!VillageSweep.ShowsSingleRice(wallet))
                    throw new InvalidOperationException("The recorded single rice ball was missed.");
                using var one = new Mat(wallet, new Rect(1194, 41, 6, 14));
                using var tens = new Mat(wallet, new Rect(1184, 41, 6, 14));
                one.CopyTo(tens);
                if (VillageSweep.ShowsSingleRice(wallet))
                    throw new InvalidOperationException("A two-digit balance was read as a single rice ball.");
                one.SetTo(Scalar.Black);
                tens.SetTo(Scalar.Black);
                if (VillageSweep.ShowsSingleRice(wallet))
                    throw new InvalidOperationException("An empty balance was read as a single rice ball.");
                using var village = new VillageSweep(assets, ocr, () => DateTimeOffset.UtcNow.AddHours(4));
                return await Run(village, village.Completion, [new(sample)], true);
            }
            case "cold-login":
            {
                const string recorded = "tests/fixtures/evidence/2026-11-24/daily-152/";
                const string prior = "tests/fixtures/evidence/2026-11-23/instance-login/";
                var notices = new List<string>();
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var daily = new DailySequence(notices.Add, navigation: navigation);
                int starts = 0;
                daily.Add("日签到", () => { Interlocked.Increment(ref starts); return null; });
                using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets, status: notices.Add);
                var device = new MockTouch();
                using var touch = new TouchLoop(device);
                await touch.Initialized;
                long sequence = 0;
                byte[] sdk = Read(recorded + "first-sdk.png"), login = Read(prior + "instance0-isolated-175002.png");
                byte[] loading = Read(recorded + "samples/094430.953.png"), home = Read(prior + "instance1-isolated-175003.png");
                await Show(sdk);
                if (device.DownCount != 0 || starts != 0) throw new InvalidOperationException("SDK sign-in accepted input.");
                await Show(login);
                await Show(sdk);
                await Show(login);
                await Show(sdk);
                await Show(login);
                await Show(loading);
                if (device.DownCount != 1 || starts != 0)
                    throw new InvalidOperationException("Login was repeated or daily tasks started during loading.");
                for (int i = 0; i < 8 && !daily.Completion.IsCompleted; i++) await Show(home);
                if (starts != 1 || !daily.Completion.IsCompletedSuccessfully || device.DownCount != 1 ||
                    notices.Count(message => message.Contains("已进入游戏主页")) != 1)
                    throw new InvalidOperationException("First daily did not resume once from the fresh home frame.");
                return new { verified = true, loginPresses = device.DownCount, sdkInputs = 0, starts };

                byte[] Read(string path)
                {
                    using var frame = Cv2.ImRead(Path.Combine(repository, path));
                    return SimulationReplay.ToCapture(frame);
                }
                async Task Show(byte[] pixels)
                {
                    for (int i = 0; i < 8; i++)
                    {
                        if (!touch.TryStamp(++sequence, out var stamp)) throw new InvalidOperationException("Replay paused.");
                        guard.Recognize(stamp, pixels);
                        if (touch.IsCurrent(stamp)) guard.Decide(stamp, touch);
                        await Task.Delay(17);
                    }
                }
            }
            case "bounty-idle-intelligence":
            {
                const string mainline = "tests/fixtures/evidence/2026-11-23/instance-login/mainline-152/";
                const string home = recent + "000000-home-home.png";
                const string hall = mainline + "frame-0613-191932.273.jpg";
                const string lobby = mainline + "frame-0615-191933.273.jpg";
                var clock = new DateTimeOffset(2026, 11, 23, 19, 19, 0, TimeSpan.FromHours(8));
                using var portraits = await IntelligencePortraits.Open(assets, offlineCpu: true);
                using var navigation = new TaskMenuNavigation(assets, ocr, offer => offer.Grade == 'A');
                using var daily = new DailySequence(_ => { }, clock: () => clock, navigation: navigation);
                DailyBounty? waiting = null;
                daily.Add("A级悬赏", () =>
                {
                    waiting = new DailyBounty(assets, ocr, 'A', null, false, true);
                    return new(waiting, waiting, waiting.Completion, () => { });
                });
                daily.Add("情报模拟战", () =>
                {
                    var match = new IntelligenceActivity(assets, ocr, portraits, false, clock: () => clock);
                    return new(match, match, match.Completion, () => { });
                });
                var exit = BountyQuotaExit('A');
                exit[1] = exit[1] with { File = mainline + "frame-0360-191725.781.jpg" };
                var proof = await Run(daily, daily.Completion, [new(home, 865, 600),
                    new("tests/fixtures/runtime/frame-worker/20261123-160114-stability-acceptance/160151.093.png", 751, 400),
                    .. exit[..^1], new(home, 864, 612), new(hall, 373, 389),
                    new(lobby, 866, 51), new(recent + "000005-tasks-reset_tasks_scroll.png", 760, 177),
                    new(recent + "000007-tasks-claim.png", 999, 210, 92), new(recent + "000010-reward-confirm_reward.png", 640, 644),
                    new(recent + "000012-tasks-reset_tasks_scroll.png", 760, 177), new(recent + "000013-tasks-scroll_tasks.png", 760, 315),
                    new("tests/fixtures/runtime/frame-worker/20261123-133938-intelligence/1795412438942420800.png", 1120, 111),
                    new(lobby, 642, 564), new(recent + "000004-event_home-tasks.png")], false);
                if (waiting is not { WaitingForInvitation: true, Parked: true })
                    throw new InvalidDataException("Waiting social bounty preempted intelligence matching.");
                return new { verified = true, matchPressed = new ScreenPoint(642, 564), proof };
            }
            case "hall-invite":
                return await VerifyHallInvite(repository, assets, ocr);
            case "friend-invite-152":
                return await VerifyHomeInvite152(repository, assets, ocr);
            case "board-invite-152":
                return await VerifyBoardInvite152(repository, assets, ocr);
            case "navigation-timeout":
                return await VerifyNavigationTimeout(repository, assets);
            case "intelligence-score-startup":
            {
                const string score = "tests/fixtures/evidence/2026-11-24/pet-feeding/1.png";
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var daily = new DailySequence(_ => { }, navigation: navigation);
                daily.Add("小屋修炼", () => null);
                using var global = new PresetConfirmation(ocr, daily, systemAssets: assets);
                return await Run(global, daily.Completion, [new(score, 640, 539),
                    new(recent + "000004-event_home-tasks.png", 50, 45),
                    new(recent + "000002-hall-hall.png", 65, 50), new(recent + "000000-home-home.png")], true);
            }
            case "quiz-152-gift":
            {
                const string gift = "tests/fixtures/evidence/2026-12-07/quiz-152-live/first-gift-question.png";
                var directory = Directory.CreateTempSubdirectory("ninja3-quiz-gift-");
                try
                {
                    var progress = new DailyProgress(assets, 0, directory.FullName);
                    using var quiz = new LandladyQuiz(assets, ocr, progress);
                    var answer = await Run(quiz, quiz.Completion,
                        [new(gift, 910, 370, WaitSeconds: 7), new(gift, Compose: image => image.SetTo(Scalar.Black))], false);
                    using var ordinary = new LandladyQuiz(assets, ocr, progress);
                    long before = ocr.Submissions;
                    var rejected = await Run(ordinary, ordinary.Completion, [new(gift, Compose: image =>
                        Cv2.Rectangle(image, new Rect(918, 133, 250, 65), Scalar.White, -1))], false,
                        () => ocr.Submissions >= before + 3, finalTimeoutSeconds: 6);
                    return new { verified = true, answer, rejected };
                }
                finally { directory.Delete(recursive: true); }
            }
            case "quiz-six":
            {
                const string question = "tests/fixtures/evidence/2026-11-23/instance-login/final-dual-release/quiz-152/190402.044.png";
                const string feedback = "tests/fixtures/evidence/2026-11-23/daily-stability/155307.717-quiz-number-feedback.png";
                var directory = Directory.CreateTempSubdirectory("ninja3-quiz-six-");
                try
                {
                    var progress = new DailyProgress(assets, 0, directory.FullName);
                    using var quiz = new LandladyQuiz(assets, ocr, progress);
                    var result = await Run(quiz, quiz.Completion, [new(question, 910, 370), new(question, Compose: image =>
                    {
                        // No feedback frame was captured for question six. Borrow just the game's wrong-answer
                        // colors from another recorded question, retaining this question's three labels.
                        using var game = Cv2.ImRead(Path.Combine(repository, feedback));
                        var edge = new Rect(1118, 352, 24, 36);
                        using var wrong = new Mat(game, edge);
                        using var selected = new Mat(image, edge);
                        wrong.CopyTo(selected);
                    })], false, () => progress.ReadQuizAnswers().Count == 1);
                    var learned = progress.ReadQuizAnswers().Single();
                    string key = string.Join('\n', new[] { "玉狐一族", "鹤之一族", "荆棘鸟家族" }.Order(StringComparer.Ordinal)
                        .Prepend("绫羽来自什么家族"));
                    if (learned.Key != key || learned.Value.Correct is not null || !learned.Value.Wrong.SequenceEqual(["玉狐一族"]))
                        throw new InvalidDataException($"Wrong question or feedback learned: {learned.Key}.");
                    return new { verified = true, touched = result, learnedFromSimulatedWrongFeedback = true };
                }
                finally { directory.Delete(recursive: true); }
            }
            case "mutual-invite":
            {
                const string home = "tests/fixtures/runtime/daily-cleanup/runs/20261123-100713-874000-house/0003-home-tap.png";
                const string invite = "tests/fixtures/runtime/daily-cleanup/runs/20261123-100713-874000-house/0004-invite-tap.png";
                const string capped = "tests/fixtures/evidence/2026-11-17/daily-exploration/112848-bounty-recruit-close.png";
                const string settled = "tests/fixtures/runtime/frame-worker/20261123-160752-stability-clean-cycle/161125.797.png";
                const string signed = "tests/fixtures/evidence/2026-11-16/daily-exploration/085540-activities.png";
                const string guest = "tests/fixtures/runtime/daily-cleanup/runs/20261119-143120-219100-bounty-S/0056-bounty_room-tap.png";
                ReplayStep cappedRoom = new(capped, 1115, 660, 35, Compose: image =>
                {
                    // The recording shows the capped A room from the captain's side. Use the guest's actual ready button.
                    using var source = Cv2.ImRead(Path.Combine(repository, guest));
                    var area = new Rect(940, 615, 340, 105);
                    using var button = new Mat(source, area);
                    using var target = new Mat(image, area);
                    button.CopyTo(target);
                });
                var checks = new List<object>();
                foreach (bool idle in new[] { true, false })
                {
                    int started = 0, monthlyStarts = 0, nextStarts = 0;
                    var signedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    var messages = new List<string>();
                    var guestQuotas = new BountyRewardQuotas();
                    using var navigation = new TaskMenuNavigation(assets, ocr, offer => offer.Grade == 'A');
                    using var sequence = new DailySequence(messages.Add, navigation: navigation, resumeInvitation: grade =>
                    {
                        started++;
                        var duty = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true, status: messages.Add,
                            rewardQuotas: guestQuotas);
                        return new(duty, duty, duty.Completion, () => { });
                    });
                    if (idle) sequence.Add("小屋修炼", () => throw new InvalidOperationException("House deadline has not arrived."),
                        recheckAt: DateTimeOffset.UtcNow.AddHours(1));
                    else
                    {
                        sequence.Add("日签到", () =>
                        {
                            monthlyStarts++;
                            var task = new MonthlySignIn(assets, ocr);
                            return new(task, task, task.Completion, () => signedIn.SetResult());
                        });
                        sequence.Add("后续任务", () => { nextStarts++; return null; });
                    }
                    ReplayStep[] steps = idle ? [new(invite, 807, 526, 16), cappedRoom, new(settled, 640, 668, 25), new(home)] :
                        [new(home, 53, 274), new(invite, 807, 526, 16), cappedRoom, new(settled, 640, 668, 25),
                         new(home, 53, 274), new(signed)];
                    checks.Add(await Run(sequence, idle ? sequence.Completion : signedIn.Task, steps, !idle,
                        () => started == 1 && messages.Any(m => m.Contains("已进入受邀"))));
                    if (!idle && (monthlyStarts != 1 || nextStarts != 0))
                        throw new InvalidDataException("Guest settlement did not resume the same daily before the next task.");
                    if (!guestQuotas.IsExhausted('A', DailyProgress.GameDay(DateTimeOffset.UtcNow)))
                        throw new InvalidDataException("The personal reward-limit message in the guest's A room was missed.");
                }
                return new { verified = true, checks };
            }
            case "house-interrupt":
            {
                const string home = recent + "000000-home-home.png";
                const string village = "tests/fixtures/evidence/2026-11-16/daily-exploration/";
                DateTimeOffset before = new(2026, 11, 23, 14, 0, 0, TimeSpan.FromHours(8));
                int monthlyStarts = 0, renewed = 0, nextStarts = 0;
                var signedIn = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var daily = new DailySequence(_ => { }, clock: () => before.AddMinutes(Volatile.Read(ref monthlyStarts)),
                    navigation: navigation);
                daily.Add("日签到", () =>
                {
                    Interlocked.Increment(ref monthlyStarts);
                    var monthly = new MonthlySignIn(assets, ocr);
                    return new(monthly, monthly, monthly.Completion, () => signedIn.SetResult());
                });
                daily.Add("小屋修炼", () =>
                {
                    var house = new HouseTraining(assets, ocr);
                    return new(house, house, house.Completion, () => renewed++, () => house.Completion.Result);
                }, recheckAt: before.AddMinutes(1));
                daily.Add("后续任务", () => { nextStarts++; return null; });
                var proof = await Run(daily, signedIn.Task, [new(home, 143, 195), new(village + "095937-house-loaded.png", 320, 650),
                    new(village + "100018-house-reward-done.png", 810, 525, 28), new(village + "100048-house-resumed.png", 65, 50),
                    new(home, 53, 274), new(village + "085540-activities.png")], true);
                if (monthlyStarts != 1 || renewed != 1 || nextStarts != 0)
                    throw new InvalidDataException("The deadline did not renew the house and resume the original sign-in.");
                return new { verified = true, monthlyStarts, renewed, nextStarts, proof };
            }
            case "shop-buttons":
            {
                const string run = "tests/fixtures/evidence/2026-11-23/instance-login/daily-shop-frames/";
                const string shelf = run + "181837.png", checkout = run + "181839.png";
                var purchase = await SimulationReplay.VerifyShop(Path.Combine(repository, shelf), Path.Combine(repository, checkout),
                    assets, null, dailyBooklet: true);
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var sequence = new DailySequence(_ => { }, navigation: navigation);
                sequence.Add("小屋训练", () => null);
                var recovery = await Run(sequence, sequence.Completion, [new(checkout, 1100, 90), new(shelf, 75, 45),
                    new("tests/fixtures/evidence/2026-11-23/instance-login/instance1-isolated-175003.png")], true);
                return new { verified = true, purchase, recovery };
            }
            case "monthly-eleven":
            {
                const string pages = "tests/fixtures/evidence/2026-11-23/instance-login/monthly-frames/";
                using var monthly = new MonthlySignIn(assets, ocr);
                var path = await Run(monthly, monthly.Completion, [
                    new(pages + "180151.png", 862, 625, SwipeEnd: new(862, 365)),
                    new(pages + "180152.png")], true);
                if (await monthly.Completion != new SignInDecision(SignInAction.Complete, 11))
                    throw new InvalidOperationException("Expected eleven confirmed sign-ins.");
                return new { verified = true, path, count = 11 };
            }
            case "monthly-twelve":
            {
                const string run = "tests/fixtures/evidence/2026-11-24/daily-152/formal/";
                const string available = run + "095232.717.png", clipped = run + "095236.815.png",
                    scrolled = run + "095240.910.png";
                var checks = new List<object>();
                foreach (ReplayStep[] route in new ReplayStep[][] {
                    [new(available, 560, 401), new(clipped)],
                    [new(clipped)], [new(scrolled)],
                    [new(clipped, 862, 625, Compose: image => Cv2.Rectangle(image, new Rect(609, 404, 52, 52), Scalar.Black, -1),
                        SwipeEnd: new(862, 365)), new(scrolled)]
                })
                {
                    using var monthly = new MonthlySignIn(assets, ocr);
                    checks.Add(await Run(monthly, monthly.Completion, route, true));
                    if (await monthly.Completion != new SignInDecision(SignInAction.Complete, 12))
                        throw new InvalidOperationException("Expected the twelfth confirmed sign-in.");
                }
                return new { verified = true, checks, count = 12 };
            }
            case "task-login":
            {
                const string login = "tests/fixtures/evidence/2026-11-23/instance-login/instance0-isolated-175002.png";
                const string home = "tests/fixtures/evidence/2026-11-23/instance-login/instance1-isolated-175003.png";
                const string archive = "tests/fixtures/evidence/2026-11-16/daily-exploration/";
                using var navigation = new TaskMenuNavigation(assets, ocr);
                using var sequence = new DailySequence(_ => { }, navigation: navigation);
                var notices = new List<string>();
                using var global = new PresetConfirmation(ocr, sequence, systemAssets: assets, status: notices.Add);
                int starts = 0;
                sequence.Add("日签到", () =>
                {
                    starts++;
                    var task = new MonthlySignIn(assets, ocr);
                    return new(task, task, task.Completion, () => { });
                });
                var path = await Run(global, sequence.Completion, [
                    new("tests/fixtures/evidence/2026-11-23/plan-switch/before.png", 852, 460, 24),
                    new(login, 640, 514), new(home, 53, 274),
                    new("tests/fixtures/evidence/2026-11-23/instance-login/family-frames/180213.png", 471, 525),
                    new("tests/fixtures/evidence/2026-11-23/instance-login/weapon-frames/180250.png", 471, 525),
                    new("tests/fixtures/evidence/2026-11-19/game-ui-navigation/network-retry.png", 637, 539),
                    new(login, 640, 514),
                    new(archive + "085540-activities.png")], true);
                int logins = notices.Count(message => message.Contains("已点击登录"));
                int homeArrivals = notices.Count(message => message.Contains("已进入游戏主页"));
                int bossDeclines = notices.Count(message => message.Contains("已拒绝家族BOSS"));
                if (starts != 1 || logins != 2 || homeArrivals != 1 || bossDeclines != 2)
                    throw new InvalidOperationException($"Unexpected login route: {starts} daily starts, {logins} logins, {homeArrivals} homes, {bossDeclines} declines.");
                foreach (ReplayStep blocked in new ReplayStep[] { new(archive + "login-trace-00.png"),
                    new(login, Compose: image => Cv2.Rectangle(image, new Rect(620, 390, 230, 80), Scalar.Black, -1)),
                    new(login, Compose: image => Cv2.Rectangle(image, new Rect(575, 485, 135, 55), Scalar.Black, -1)) })
                {
                    using var idle = new TaskMenuNavigation(assets, ocr);
                    var hold = new NavigationHold(idle, TaskMenuDestination.Home);
                    using var guard = new PresetConfirmation(ocr, hold, systemAssets: assets);
                    await Run(guard, hold.Completion, [blocked], true);
                }
                using var source = Cv2.ImRead(Path.Combine(repository, login));
                using var upright = new Mat();
                Cv2.CvtColor(source, upright, ColorConversionCodes.BGR2RGBA);
                using var reader = new GameScreenReader(assets, systemControlsOnly: true);
                using var touch = new TouchLoop(new ReplayDevice([new("stale login")], [[]]));
                await touch.Initialized;
                if (!touch.TryStamp(1, out var stamp) || reader.ReadLoginPage(stamp, upright) is not { } original)
                    throw new InvalidOperationException("152 login control missing.");
                var expired = original with { Frame = stamp with { CapturedAt = stamp.CapturedAt - Qpc.Milliseconds(201) } };
                var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (expired.EnterSelectedServer(touch, receipt) || !touch.ChangeScene(stamp) ||
                    original.EnterSelectedServer(touch, receipt))
                    throw new InvalidOperationException("Login accepted a stale frame or a cancelled scene.");
                return new { verified = true, path, dailyStarts = starts, loginPresses = logins, homeArrivals, bossDeclines,
                    protectedFrames = 3, staleInputsRejected = 2 };
            }
            case "task-navigation":
            {
                const string xumiRun = "tests/fixtures/runtime/frame-worker/20261123-135021-daily-xumi/";
                const string tasks = xumiRun + "1795413258992698400.png";
                const string lobby = xumiRun + "1795413102963786400.png";
                const string setup = xumiRun + "1795413153933480400.png";
                const string hall = xumiRun + "1795413096941638200.png";
                const string home = xumiRun + "1795413027874652100.png";
                var checks = new List<object>();
                async Task Route(string target, params ReplayStep[] steps)
                {
                    using var navigation = new TaskMenuNavigation(assets, ocr);
                    using var daily = new DailySequence(_ => { }, navigation: navigation);
                    daily.Add(target, () => null);
                    checks.Add(await Run(daily, daily.Completion, steps, true));
                }
                await Route("深渊备战", new(tasks, 1081, 112), new(lobby, 47, 40), new(hall, 65, 50), new(home));
                await Route("深渊备战", new(setup, 47, 40), new(lobby, 47, 40), new(hall, 65, 50), new(home));
                await Route("须弥幻境", new ReplayStep(tasks));
                await Route("须弥幻境", new ReplayStep(setup));
                await Route("须弥幻境", new(abyss + "worker-reward.png", 984, 201),
                    new(abyss + "repeat-stall-after-settlement.png", 42, 43),
                    new(abyss + "dungeons.png", 52, 56), new(abyss + "family.png", 90, 65), new(home));
                const string family = "tests/fixtures/evidence/2026-11-16/daily-exploration/";
                await Route("须弥幻境", new(family + "172909-family-after-load.png", 640, 650),
                    new(abyss + "family.png", 90, 65), new(home));
                await Route("须弥幻境", new(family + "090013-family-blessing.png", 50, 55),
                    new(abyss + "family.png", 90, 65), new(home));
                await Route("深渊备战", new ReplayStep(abyss + "worker-reward.png"));
                await Route("深渊备战", new ReplayStep(abyss + "dungeons.png"));
                const string bountyNavigation = "tests/fixtures/runtime/daily-cleanup/runs/20261119-134910-075600-bounty-A/";
                await Route("好友饭团",
                    new("tests/fixtures/evidence/2026-11-23/mumu-sdk-session/current.png", 750, 350),
                    new("tests/fixtures/evidence/2026-11-17/daily-exploration/112848-bounty-recruit-close.png", 65, 50),
                    new(family + "134425-bounty-leave-room.png", 810, 525),
                    new(bountyNavigation + "0016-bounty_daily-tap.png", 65, 50),
                    new(bountyNavigation + "0006-bounty_hub-tap.png", 65, 50), new(hall, 65, 50), new(home));
                await Route("忍村试炼", new(bountyNavigation + "0015-bounty_grade-tap.png", 895, 165),
                    new(bountyNavigation + "0016-bounty_daily-tap.png", 65, 50), new(home));
                const string pets = "tests/fixtures/runtime/daily-cleanup/runs/20261119-115110-740100-pet_feed/";
                await Route("竞技场结算", new(pets + "0003-pet-routes-tap.png", 65, 50),
                    new(pets + "0002-pet-main-tap.png", 65, 50), new(home));
                const string quiz = "tests/fixtures/runtime/daily-cleanup/runs/20261123-102053-913000-landlady_quiz/0005-landlady-quiz-wait.png";
                const string arena = "tests/fixtures/runtime/daily-cleanup/runs/20261123-102014-795500-arena_reward/";
                await Route("老板娘问答", new ReplayStep(quiz));
                await Route("免费咒印", new(quiz, 60, 50), new(arena + "0003-arena-tap.png", 60, 50),
                    new(arena + "0004-arena-menu-tap.png", 75, 55), new(home));
                using (var navigation = new TaskMenuNavigation(assets, ocr))
                {
                    var hold = new NavigationHold(navigation, TaskMenuDestination.Xumi);
                    checks.Add(await Run(hold, hold.Completion, [new(abyss + "worker-battle.png")], true));
                }
                return new { verified = true, checks };
            }
            case "draw-rewards":
            {
                const string archive = "tests/fixtures/evidence/2026-11-16/daily-exploration/";
                const string weapon = "tests/fixtures/evidence/2026-11-23/instance-login/weapon-frames/180315.png";
                const string curse = archive + "090225-curse-result.png";
                var checks = new List<object>();
                using (var paid = new FreeDailyAttempt(assets, ocr, FreeDailyKind.Weapon))
                {
                    checks.Add(await Run(paid, paid.Completion,
                        [new("tests/fixtures/evidence/2026-11-23/instance-login/instance0-isolated-181742.png")], true));
                    foreach (string text in new[] { "28/1召唤一次", "10小时42分", "10小时42分。28/10召唤十次" })
                        if (FreeDailyAttempt.IsCompleted(FreeDailyKind.Weapon, text))
                            throw new InvalidOperationException("Missing same-frame single-draw cooldown evidence.");
                }
                foreach (var (kind, result, cooldown) in new[] {
                    (FreeDailyKind.Weapon, weapon, archive + "084716-weapon-done.png"),
                    (FreeDailyKind.Curse, curse, archive + "090243-curse-done.png") })
                {
                    using var attempt = new FreeDailyAttempt(assets, ocr, kind);
                    checks.Add(await Run(attempt, attempt.Completion,
                        [new(result, 460, 666), new(cooldown)], true));
                    using var navigation = new TaskMenuNavigation(assets, ocr);
                    using var daily = new DailySequence(_ => { }, navigation: navigation);
                    daily.Add("免费咒印", () => null);
                    checks.Add(await Run(daily, daily.Completion,
                        [new(result, 460, 666), new(cooldown, kind == FreeDailyKind.Weapon ? 40 : 78, 50),
                         new("tests/fixtures/evidence/2026-11-23/instance-login/instance1-isolated-175003.png")], true));
                }
                return new { verified = true, checks };
            }
            case "curse-entry":
            {
                const string pages = "tests/fixtures/evidence/2026-11-16/daily-exploration/";
                const string dailies = "tests/fixtures/runtime/daily-cleanup/runs/";
                var checks = new List<object>();
                foreach (var entry in new ReplayStep[] {
                    new(dailies + "20261123-100835-499000-curse/0075-summon-tap.png", 104, 557),
                    new(dailies + "20261123-100750-568900-weapon/0006-weapon-done.png", 95, 416) })
                {
                    using var curse = new FreeDailyAttempt(assets, ocr, FreeDailyKind.Curse);
                    checks.Add(await Run(curse, curse.Completion, [
                        entry, new(pages + "090139-gold-vault.png", 1215, 365),
                        new(pages + "090157-curse-free.png", 430, 625), new(pages + "090243-curse-done.png")], true));
                }
                return new { verified = true, checks };
            }
            case "intelligence-match":
                using (var portraits = await IntelligencePortraits.Open(assets, offlineCpu: false))
                using (var match = new IntelligenceActivity(assets, ocr, portraits, continuous: false))
                {
                    const string matchRun = runs + "20261123-102808-970900/";
                    var inputs = new HashSet<string> { "select_card", "place", "prepare", "refresh", "result_confirm" };
                    var files = Directory.EnumerateFiles(Path.Combine(repository, matchRun), "*-battle-*.png")
                        .Where(file => inputs.Contains(Path.GetFileNameWithoutExtension(file).Split('-')[2]))
                        .Order(StringComparer.Ordinal).ToArray();
                    List<ReplayStep> rounds = [];
                    foreach (var line in File.ReadLines(Path.Combine(repository, matchRun, "events.jsonl")))
                    {
                        using var document = System.Text.Json.JsonDocument.Parse(line);
                        var record = document.RootElement;
                        if (!record.TryGetProperty("action", out var action) || !inputs.Contains(action.GetString()!))
                            continue;
                        string file = files[rounds.Count];
                        if (!file.EndsWith("-" + action.GetString() + ".png", StringComparison.Ordinal))
                            throw new InvalidDataException(file);
                        var point = record.GetProperty("point");
                        rounds.Add(new(matchRun + Path.GetFileName(file), point[0].GetInt32(), point[1].GetInt32()));
                    }
                    if (rounds.Count != files.Length || files.Count(file => file.EndsWith("-prepare.png")) != 5)
                        throw new InvalidDataException("Incomplete five-round intelligence recording.");
                    rounds.AddRange([new(matchRun + "000066-event_home-wait.png", 866, 51),
                        new(old + "000002-tasks-reset_tasks_scroll.png", 760, 177),
                        new(old + "000003-tasks-scroll_tasks.png", 760, 315),
                        new(old + "000004-tasks-close_tasks.png", 1120, 111),
                        new(old + "000045-event_home-wait.png", 50, 45),
                        new(recent + "000002-hall-hall.png", 50, 45),
                        new(recent + "000000-home-home.png")]);
                    return await Run(match, match.Completion, rounds.ToArray(), true);
                }
            case "bounty-defeat":
            {
                const string evidence = "tests/fixtures/evidence/2026-11-23/instance-login/";
                const string recording = "tests/fixtures/runtime/frame-worker/20261123-182834-152-daily-candidate/";
                const string defeat = evidence + "bounty-friend-defeat.png";
                const string board = recording + "183054.513.png";
                const string leave = "tests/fixtures/evidence/2026-11-16/daily-exploration/134425-bounty-leave-room.png";
                var checks = new List<object>();
                var notices = new List<string>();
                BountySocialGoal? remaining = null;
                bool exhausted = false;
                using (var bounty = new DailyBounty(assets, ocr, 'A', null, true, true, () => exhausted = true,
                    status: notices.Add, targetsChanged: targets => remaining = targets))
                {
                    checks.Add(await Run(bounty, bounty.Completion, [new(defeat, 640, 542),
                        new(recording + "183108.481.png", 65, 50),
                        new(leave, 810, 525),
                        new(board, 330, 670),
                        new(recording + "183056.508.png", 1025, 155), new(board, 380, 172),
                        new(recording + "182924.483.png", 810, 170), new(board)], false,
                        () => bounty.CanYield));
                    if (exhausted || remaining != BountySocialGoal.Friend || !notices.Any(n => n.Contains("挑战失败")))
                        throw new InvalidOperationException("The failed round did not preserve its observed rewards and quota.");
                }
                using (var guest = new DailyBounty(assets, ocr, 'S', null, false, false, invitedMatch: true))
                {
                    const string guestRoom = "tests/fixtures/runtime/daily-cleanup/runs/20261119-143120-219100-bounty-S/0056-bounty_room-tap.png";
                    checks.Add(await Run(guest, guest.Completion, [new(guestRoom, 1115, 660, 35),
                        new(evidence + "instance1-isolated-183525.png", 640, 542),
                        new(guestRoom, 65, 50), new(leave, 810, 525), new(board, 65, 50),
                        new(recording + "182920.511.png", 65, 50), new(evidence + "instance1-isolated-175003.png")], true));
                }
                foreach (var file in new[] { defeat, evidence + "instance1-isolated-183525.png" })
                {
                    using var nav = new TaskMenuNavigation(assets, ocr);
                    using var daily = new DailySequence(_ => { }, navigation: nav);
                    daily.Add("日签到", () => null);
                    ReplayStep home = new(evidence + "instance1-isolated-175003.png");
                    ReplayStep[] afterDefeat = file == defeat
                        ? [new(file, 640, 542), new(evidence + "final-dual-release/instance0-1858/185719.255.png", 65, 50),
                           new(leave, 810, 525), new(board, 65, 50), new(recording + "182920.511.png", 65, 50), home]
                        : [new(file, 640, 542), home];
                    checks.Add(await Run(daily, daily.Completion, afterDefeat, true));
                }
                using var reader = new GameScreenReader(assets, navigation: true, freeAttempts: true, dailyBounty: true);
                foreach (var hidden in new[] { new Rect(500, 35, 270, 141), new(410, 292, 213, 49), new(575, 513, 132, 60) })
                {
                    using var frame = Cv2.ImRead(Path.Combine(repository, defeat));
                    Cv2.Rectangle(frame, hidden, Scalar.Black, -1);
                    using var upright = new Mat();
                    Cv2.CvtColor(frame, upright, ColorConversionCodes.BGR2RGBA);
                    reader.ReadHall(upright);
                    if (reader.ReadBountyDefeat(default) is not null)
                        throw new InvalidOperationException("Bounty defeat requires its title, damage and confirm controls.");
                }
                return new { verified = true, checks, protectedFrames = 3 };
            }
            case "bounty-quick-join":
            {
                const string session = "tests/fixtures/experiments/2026-11-30/bounty-alt-final-pair/";
                const string board = "tests/fixtures/experiments/2026-11-30/bounty-alt-live/185-08-06-51.png";
                const string tasks = session + "185-08-18-02.png";
                const string exhausted = "tests/fixtures/evidence/2026-12-01/bounty-invitation/board-before.png";
                DailyBountyFactory factory = DailyBounty.Create;
                using var file = LoadPlugin("bounty", ref factory);
                ReplayStep[] checkQuota = [new(board, 330, 670), new(tasks, 1025, 155),
                    new(board, 380, 172), new(session + "185-free-already.png", 810, 170)];
                using var bounty = factory(assets, ocr, 'A', null, activeInvite: true, passiveInvite: true);
                // Both cards have an available slot. Only the footer button may be pressed, once per attempt.
                var replay = await Run(bounty, bounty.Completion, [.. checkQuota,
                    new(board, 1120, 670, ExpireFirstPress: true, WaitSeconds: 5),
                    new(session + "152-08-18-21.png", 1115, 660, 30),
                    new(session + "185-08-19-33.png", 649, 677, 20),
                    new(board, 330, 670), new(tasks, 1025, 155),
                    new(board, 1120, 670), new(board)], false, () => bounty.CanYield, finalTimeoutSeconds: 8);
                // No other work took the offered turn. Retry once, then fall back to hosting a room.
                var retry = await Run(bounty, bounty.Completion, [
                    new(board, 1120, 670), new(board, 875, 670, MinimumSeconds: 7),
                    new(session + "185-08-18-10.png")], false);
                // Keep the A cards visible while the selected grade is D. A mismatched room must be left.
                using var lower = factory(assets, ocr, 'D', null, activeInvite: false, passiveInvite: false);
                var differentGrade = await Run(lower, lower.Completion, [.. checkQuota,
                    new(board, 1120, 670, Compose: image =>
                    {
                        using var grade = Cv2.ImRead(Path.Combine(assets, "bounty-daily/grade-D.png"));
                        using var selection = new Mat(image, new Rect(706, 646, grade.Width, grade.Height));
                        grade.CopyTo(selection);
                    }),
                    new(session + "152-08-18-21.png", 65, 50), new(board)], false);
                using var social = factory(assets, ocr, 'A', null, activeInvite: true, passiveInvite: false);
                var noQuota = await Run(social, social.Completion, [.. checkQuota,
                    new(exhausted, 875, 670), new(session + "185-08-18-10.png")], false);
                return new { verified = true, version = ActivityPlugins.VersionOf(factory), replay, retry, differentGrade, noQuota };
            }
            case "bounty":
                const string regular = "tests/fixtures/runtime/daily-cleanup/runs/20261119-134910-075600-bounty-A/";
                const string previousGrade = "tests/fixtures/runtime/daily-cleanup/runs/20261116-135300-314700-bounty-D/";
                using (var bounty = new DailyBounty(assets, ocr, 'A', null, activeInvite: false, passiveInvite: false))
                    return await Run(bounty, bounty.Completion, [
                        new(regular + "0006-bounty_hub-tap.png", 155, 675),
                        new(regular + "0008-bounty_tasks-tap.png", 1025, 155),
                        new(regular + "0009-bounty_hub-tap.png", 360, 400),
                        new(regular + "0011-bounty_daily-tap.png", 380, 172),
                        new("tests/fixtures/runtime/daily-cleanup/runs/20261123-101544-815900-bounty-A/0020-bounty_free-tap.png", 810, 170),
                        new(previousGrade + "0011-bounty_daily-tap.png", 730, 670),
                        new(previousGrade + "0010-bounty_grade-tap.png", 640, 423),
                        new(regular + "0015-bounty_grade-tap.png", 640, 490),
                        new(regular + "0016-bounty_daily-tap.png", 1120, 670, 16),
                        new(regular + "0020-bounty_room-tap.png")], false);
            case "bounty-capped-room":
            case "bounty-recruit-room":
            case "bounty-offline-roster":
            case "bounty-guest-room":
                using (var bounty = new DailyBounty(assets, ocr, activity == "bounty-guest-room" ? 'S' : 'A',
                    null, activeInvite: true, passiveInvite: false))
                    return await Run(bounty, bounty.Completion,
                        activity == "bounty-offline-roster" ? OfflineRosterSteps() : BountyRoomSteps(activity), false);
            case "bounty-quota-handoff":
            {
                bool quotaUsed = false;
                var startedS = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                using var daily = new DailySequence(_ => { });
                DailyBounty? bounty = null;
                daily.Add("普通日常", () => startedS.Task.IsCompleted ? null :
                    throw new InvalidOperationException("普通日常不应抢在A/S悬赏之前。"));
                daily.Add("A级悬赏", () =>
                {
                    bounty = new DailyBounty(assets, ocr, 'A', null, true, false,
                        quotaExhausted: () => quotaUsed = true, giveOrdersPriority: () => true);
                    return new(bounty, bounty, bounty.Completion, () => { });
                }, eligible: () => !startedS.Task.IsCompleted, highPriority: true);
                daily.Add("S级悬赏", () =>
                {
                    startedS.SetResult();
                    return null;
                }, eligible: () => quotaUsed, highPriority: true);
                var result = await Run(daily, startedS.Task, BountyQuotaExit('A'), true);
                if (bounty is not { Parked: true }) throw new InvalidOperationException("S started before A returned home.");
                return result;
            }
            case "bounty-s-refresh":
            {
                const string first = "tests/fixtures/runtime/daily-cleanup/runs/20261119-143120-219100-bounty-S/";
                const string later = "tests/fixtures/runtime/daily-cleanup/runs/20261119-144753-036000-bounty-S/";
                string available = first + "0008-bounty_order-tap.png";
                using var model = new BountyBadgeMatcher(assets);
                using var reference = await RankModel.Open(Path.Combine(assets, "rank-s-board.onnx"), false, false, 6);
                ScreenPoint[] badges = [new(90, 185), new(460, 185), new(830, 185), new(90, 361), new(460, 361), new(830, 361)];
                long sequence = 0;
                foreach (string directory in new[] { first, later })
                    foreach (string file in Directory.EnumerateFiles(Path.Combine(repository, directory), "*bounty_order*.png"))
                    {
                        using var gray = Cv2.ImRead(file, ImreadModes.Grayscale);
                        if (gray.Size() != new Size(1280, 720)) throw new InvalidDataException("悬赏徽记对照帧尺寸错误。");
                        var stamp = new FrameStamp(++sequence, 1, Qpc.Now);
                        float[] expected = reference.Errors(stamp, gray, badges).ToArray();
                        float[] actual = model.Errors(stamp, gray, badges).ToArray();
                        if (expected.Where((score, i) => Math.Abs(score - actual[i]) > .0002f || (score < .012f) != (actual[i] < .012f)).Any())
                            throw new InvalidDataException($"S 徽记找图与原模型没有保持相同判定。{Path.GetFileName(file)}");
                    }
                if (sequence < 2) throw new InvalidDataException("缺少原始 S 级悬赏列表对照帧。");
                using var bounty = new DailyBounty(assets, ocr, 'S', model, true, false);
                return await Run(bounty, bounty.Completion, [..BountyQuotaExit('S')[..3],
                    new(later + "0012-bounty_order-tap.png", 1146, 171, 25),
                    new(available, 401, 307, 25),
                    new(available, 401, 307, 25),
                    new(available, 401, 307, 25), new(first + "0056-bounty_room-tap.png")], false);
            }
            case "bounty-team-channel":
            {
                const string frames = "tests/fixtures/evidence/2026-11-17/daily-exploration/";
                var poster = new RegionRecruitment(teamChannel: true);
                var taps = new List<ScreenPoint>();
                var messages = new List<string>();
                int closes = 0;
                long now = Qpc.Now;
                poster.Begin(now, Tap, new(1196, 59));
                await Feed("100839-recruit-region-channel.png", 1);
                await Feed("100747-recruit-third-tab.png", 2);
                await Feed("100747-recruit-third-tab.png", 3);
                await Feed("100939-send-a-team-recruitment.png", 4);
                if (taps.Count != 3 || taps[1].X != 1212 || taps[2].Y is < 575 or > 630 || closes != 1 ||
                    !poster.Sent || !poster.Finished || !messages.SequenceEqual(["悬赏组队频道招募已发送。"]))
                    throw new InvalidOperationException($"悬赏必须切到组队频道只发一次，并确认冷却：{string.Join(",", taps)}。");
                return new { verified = true, taps, closes };

                async Task Feed(string file, int index)
                {
                    using var image = Cv2.ImRead(Path.Combine(repository, frames + file));
                    using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
                    using var bgra = image.CvtColor(ColorConversionCodes.BGR2BGRA);
                    var frame = new FrameStamp(index * 2, 1, Qpc.Now);
                    if (BountyRosterPage.Read(frame, rgba)?.Tab != BountyRecruitTab.Chat)
                        throw new InvalidOperationException("实拍未识别为悬赏聊天抽屉。");
                    ocr.Submit(frame, "team-channel-replay", bgra, new Rect(813, 349, 467, 353));
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(15);
                        if (ocr.TakeConfirmed(frame with { Sequence = frame.Sequence + 1 }, item => item.Frame == frame) is not { } scanned)
                            continue;
                        if (scanned.Error is { } error) throw error;
                        poster.Run(now + Qpc.Milliseconds(index * 400), scanned.Words, bgra, bgra, rgba, Tap,
                            () => { closes++; return true; }, messages.Add);
                        return;
                    }
                    throw new TimeoutException("读取悬赏频道实拍标识超时。");
                }

                bool Tap(ScreenPoint point) { taps.Add(point); return true; }
            }
            case "bounty-quota-evidence":
            {
                var shared = new BountyRewardQuotas();
                var evidence = new List<object>();
                DateOnly today = DailyProgress.GameDay(DateTimeOffset.UtcNow);
                foreach (char grade in "AS")
                {
                    using var normal = new DailyBounty(assets, ocr, grade, null, false, false, rewardQuotas: shared);
                    if (normal.RewardQuotaExhausted)
                        throw new InvalidDataException($"Unobserved grade {grade} inherited a different grade's quota.");
                    evidence.Add(await Run(normal, CheckDeferred(normal.Completion), BountyQuotaExit(grade), true));
                    using var invited = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true, rewardQuotas: shared);
                    using var other = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true);
                    if (!normal.RewardQuotaExhausted || !invited.RewardQuotaExhausted || other.RewardQuotaExhausted)
                        throw new InvalidDataException($"The personal {grade} quota failed normal, guest or instance isolation.");
                }
                DateTimeOffset beforeReset = new(2026, 11, 24, 4, 59, 59, TimeSpan.FromHours(8));
                DateOnly before = DailyProgress.GameDay(beforeReset), after = DailyProgress.GameDay(beforeReset.AddSeconds(1));
                foreach (char grade in "DCBAS")
                {
                    var quotas = new BountyRewardQuotas();
                    quotas.Observe(grade, before, true);
                    if ("DCBAS".Any(other => quotas.IsExhausted(other, before) != (other == grade) || quotas.IsExhausted(other, after)))
                        throw new InvalidDataException($"Grade or 05:00 reset leaked a {grade} quota.");
                    quotas.Observe(grade, before, false);
                    if (quotas.IsExhausted(grade, before)) throw new InvalidDataException("A positive quota must clear an observed limit.");
                }
                const string cappedRoom = "tests/fixtures/evidence/2026-11-17/daily-exploration/112848-bounty-recruit-close.png";
                const string plainRoom = "tests/fixtures/runtime/daily-cleanup/runs/20261119-143120-219100-bounty-S/0056-bounty_room-tap.png";
                using var capped = RewardHeader(cappedRoom);
                using var plain = RewardHeader(plainRoom);
                async Task<OcrQueue.Word[]> ReadHeader(Mat header, long sequence)
                {
                    var source = new FrameStamp(sequence, 1, Qpc.Now);
                    ocr.Submit(source, "room-reward", header);
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (DateTime.UtcNow < deadline)
                    {
                        await Task.Delay(20);
                        if (ocr.TakeConfirmed(source with { Sequence = sequence + 1 }, item => item.Frame == source) is { } observed)
                            return observed.Error is null ? observed.Words : throw observed.Error;
                    }
                    throw new InvalidOperationException("Room reward text was not read.");
                }
                Mat RewardHeader(string file)
                {
                    using var screen = Cv2.ImRead(Path.Combine(repository, file));
                    using var crop = new Mat(screen, BountyRewardQuotas.RoomRewardArea);
                    return crop.CvtColor(ColorConversionCodes.BGR2BGRA);
                }
                var capWords = await ReadHeader(capped, 1);
                var plainWords = await ReadHeader(plain, 3);
                if (!ReverseBounty.RoomShowsRewardLimit(capWords, capped, capped) ||
                    ReverseBounty.RoomShowsRewardLimit(capWords, capped, plain) ||
                    ReverseBounty.RoomShowsRewardLimit(plainWords, plain, plain))
                    throw new InvalidDataException("The room banner must explicitly show the current player's reward limit.");
                return new { verified = true, exhausted = new[] { 'A', 'S' }.Where(g => shared.IsExhausted(g, today)),
                    grades = "DCBAS", resetAtFive = true, roomBanner = true, evidence };
            }
            case "bounty-invite-rows":
                return await VerifyRecruitRows(repository, assets, ocr);
            case "bounty-ready-teammate":
            {
                List<object> rooms = [];
                foreach (string room in new[] { "invited", "stranger", "empty" })
                {
                    using var flow = new DailyBounty(assets, ocr, 'A', null, activeInvite: true, passiveInvite: false);
                    var result = await Run(flow, flow.Completion, ReadyTeammateSteps(room), false);
                    if (flow.SocialInviteTargets != BountySocialGoal.Family)
                        throw new InvalidOperationException("The captain must recruit for the family objective.");
                    rooms.Add(new { room, result });
                }
                return new { verified = true, thirdSlotEmpty = true, rooms };
            }
            case "bounty-online-roster":
                using (var flow = new DailyBounty(assets, ocr, 'A', null, activeInvite: true, passiveInvite: false))
                {
                    var result = await Run(flow, flow.Completion, OnlineRosterSteps(repository), false);
                    if (flow.SocialInviteTargets != BountySocialGoal.Friend)
                        throw new InvalidOperationException("The replay must exercise the friend-only goal.");
                    return new { verified = true, uniqueFriendInvites = 9, repeatedRowsSkipped = 2, wrongSourceSkipped = true,
                        retainedOfflinePosition = true, expiredTopSwipeRetried = true,
                        returnedToRoom = true, secondPage = "composed from recorded roster rows", result };
                }
            case "bounty-source-friend":
            case "bounty-source-family":
                bool familyOnly = activity == "bounty-source-family";
                using (var flow = new DailyBounty(assets, ocr, 'A', null, activeInvite: true, passiveInvite: false))
                {
                    var result = await Run(flow, CheckDeferred(flow.Completion, "招募未能推进"),
                        BountySocialSteps(familyOnly), true);
                    var expected = familyOnly ? BountySocialGoal.Family : BountySocialGoal.Friend;
                    if (flow.SocialInviteTargets != expected) throw new InvalidOperationException("Wrong remaining invitation source.");
                    return new { verified = true, expected, result };
                }
            case "bounty-source-claim":
                using (var flow = new DailyBounty(assets, ocr, 'A', null, activeInvite: true, passiveInvite: false))
                    return await Run(flow, flow.Completion, [
                        new("tests/fixtures/runtime/daily-cleanup/runs/20261118-102436-170900-bounty-A/0010-bounty_tasks-tap.png", 919, 269, 18),
                        new("tests/fixtures/evidence/2026-11-17/daily-exploration/112544-bounty-task-panel.png",1025,155),
                        new("tests/fixtures/runtime/frame-worker/20261123-153247-recovery-bounties/153329.592.png")], false);
            case "bounty-combat-transition":
                return await VerifyBountyCombatTransition(repository, assets, ocr);
            case "bounty-ninjutsu":
                return await VerifyBountyNinjutsu(repository, assets);
            case "bounty-quota-ninjutsu":
                return await VerifyQuotaNinjutsu(repository, assets);
            case "bounty-coin-movement":
                return await VerifyBountyCoinMovement(repository, assets);
            case "bounty-hall-recovery":
                using (var bounty = new DailyBounty(assets, ocr, 'A', null, false, false))
                {
                    const string hall = "tests/fixtures/runtime/frame-worker/20261123-155031-stability-cycle/";
                    return await Run(bounty, bounty.Completion, [new(hall + "155228.787.png", 1050, 400),
                        new(hall + "155231.806.png", 54, 400), new(regular + "0006-bounty_hub-tap.png", 155, 675),
                        new(regular + "0008-bounty_tasks-tap.png")], false);
                }
            case "bounty-locked":
                using (var bounty = new DailyBounty(assets, ocr, 'S', null, false, false))
                {
                    var completion = CheckDeferred(bounty.Completion, "须通过等级测试后开启");
                    return await Run(bounty, completion, [new(regular + "0006-bounty_hub-tap.png", 155, 675),
                        new(regular + "0008-bounty_tasks-tap.png", 1025, 155), new(regular + "0006-bounty_hub-tap.png", 930, 400),
                        new(previousGrade + "0000-bounty_locked-tap.png", 65, 50), new(regular + "0006-bounty_hub-tap.png", 65, 50),
                        new(recent + "000002-hall-hall.png", 65, 50), new(recent + "000000-home-home.png")], true);
                }
            case "bounty-hall-ends":
                using (var bounty = new DailyBounty(assets, ocr, 'A', null, false, false))
                {
                    const string hall = "tests/fixtures/runtime/frame-worker/20261123-155031-stability-cycle/155228.787.png";
                    return await Run(bounty, CheckDeferred(bounty.Completion, "卡片列表两端"),
                        [new(hall, 1050, 400), new(hall, 300, 400), new(hall, 65, 50), new(recent + "000000-home-home.png")], true);
                }
            case "bounty-hall-centered":
                using (var bounty = new DailyBounty(assets, ocr, 'A', null, false, false))
                    return await Run(bounty, bounty.Completion, [
                        new("tests/fixtures/runtime/frame-worker/20261123-160114-stability-acceptance/160151.093.png", 751, 400),
                        new(regular + "0006-bounty_hub-tap.png", 155, 675), new(regular + "0008-bounty_tasks-tap.png")], false);
            case "bounty-no-team":
                using (var bounty = new DailyBounty(assets, ocr, 'A', null, false, false))
                    return await Run(bounty, bounty.Completion, [new(regular + "0021-bounty_leave-tap.png", 810, 525),
                        new(regular + "0006-bounty_hub-tap.png", 155, 675), new(regular + "0008-bounty_tasks-tap.png", 1025, 155),
                        new(regular + "0009-bounty_hub-tap.png", 360, 400), new(regular + "0011-bounty_daily-tap.png", 380, 172),
                        new("tests/fixtures/runtime/daily-cleanup/runs/20261123-101544-815900-bounty-A/0020-bounty_free-tap.png",810, 170),
                        new(regular + "0024-bounty_daily-tap.png", 1120, 670, 16), new(regular + "0024-bounty_daily-tap.png")],
                        false, () => bounty.CanYield, finalTimeoutSeconds: 8);
            case "bounty-social-quota":
            {
                List<object> checks = [];
                foreach (var (grade, delegated) in new[] { ('S', true), ('S', false), ('A', false) })
                {
                    using var bounty = new DailyBounty(assets, ocr, grade, null, false, false,
                        regularHandlesSocial: delegated);
                    var completion = delegated ? bounty.Completion : CheckDeferred(bounty.Completion);
                    checks.Add(await Run(bounty, completion, BountyQuotaExit(grade), true));
                    if (delegated && !bounty.CompletionMessage.Contains("普通悬赏继续处理"))
                        throw new InvalidOperationException("Unclaimed social rewards were reported complete.");
                }
                return new { verified = true, checks };
            }
            case "xumi":
                using (var trial = new XumiTrials(assets, ocr))
                    return await Run(trial, trial.Completion, XumiSettlementSteps(), false);
            case "intelligence-152-rows":
            {
                const string field = "tests/fixtures/evidence/2026-11-24/daily-152/formal/";
                const string scrolled = field + "100842.544.png", fireReward = field + "101314.437.png";
                using var portraits = await IntelligencePortraits.Open(assets, offlineCpu: true);
                using var incomplete = new IntelligenceActivity(assets, ocr, portraits, continuous: false);
                var partial = await Run(incomplete, incomplete.Completion, [
                    new(scrolled, 760, 177), new(scrolled, 760, 315),
                    new(scrolled, 760, 315), new(scrolled, 1120, 111), new(field + "101318.585.png")
                ], false, () => incomplete.CanYield);
                using var reward = new IntelligenceActivity(assets, ocr, portraits, continuous: false);
                var claim = await Run(reward, reward.Completion, [
                    new(fireReward, 760, 177), new(fireReward, 982, 235, 30),
                    new(recent + "000010-reward-confirm_reward.png", 640, 644), new(field + "101318.585.png")
                ], false);
                return new { verified = true, partial, claim };
            }
            case "intelligence":
                using (var portraits = await IntelligencePortraits.Open(assets, offlineCpu: false))
                {
                    using var complete = new IntelligenceActivity(assets, ocr, portraits, continuous: false);
                    object claimed = await Run(complete, complete.Completion, [
                        new(old + "000044-battle-result_confirm.png", 640, 541),
                        new(old + "000045-event_home-wait.png", 866, 51),
                        new(old + "000002-tasks-reset_tasks_scroll.png", 760, 177),
                        new(old + "000003-tasks-scroll_tasks.png", 760, 315),
                        new(old + "000004-tasks-close_tasks.png", 1120, 111),
                        new(old + "000045-event_home-wait.png", 50, 45),
                        new(recent + "000002-hall-hall.png", 50, 45),
                        new(recent + "000000-home-home.png")], true);
                    using var incomplete = new IntelligenceActivity(assets, ocr, portraits, continuous: false);
                    object partial = await Run(incomplete, incomplete.Completion, [
                        new(recent + "000005-tasks-reset_tasks_scroll.png", 760, 177),
                        new(recent + "000007-tasks-claim.png", 999, 210, 92),
                        new(recent + "000010-reward-confirm_reward.png", 640, 644),
                        new(recent + "000012-tasks-reset_tasks_scroll.png", 760, 177),
                        new(recent + "000013-tasks-scroll_tasks.png", 760, 315),
                        new("tests/fixtures/runtime/frame-worker/20261123-133938-intelligence/1795412438942420800.png", 1120, 111),
                        new(recent + "000004-event_home-tasks.png")], false, () => incomplete.CanYield);
                    return new { verified = true, activity, claimed, partial };
                }
            case "weekend":
                using (var model = await WeekendModel.Open(Path.Combine(assets, "weekend-matcher"), offlineCpu: false))
                using (var race = new WeekendRace(assets, ocr, model, "multiplayer", "daily"))
                    return await Run(race, race.Completion, [
                        new(weekend + "56-01-summary.png", 640, 667),
                        new(weekend + "18-activity-home.png", 990, 50),
                        new(weekend + "tasks-claim/000.png", 1110, 680),
                        new(weekend + "tasks-claim/004.png", 640, 644),
                        new("tests/fixtures/runtime/weekend-race/runs/20261122-194158-359700/1795347721003487200-tasks.png", 1160, 105),
                        new(weekend + "18-activity-home.png", 65, 45),
                        new(recent + "000002-hall-hall.png", 50, 45),
                        new(recent + "000000-home-home.png")], true);
            case "family-abyss-scroll-join":
            case "family-abyss-scroll-refresh":
            case "family-abyss-scroll-return":
            case "family-abyss-scroll-middle":
            case "family-abyss-scroll-middle-return":
            {
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 41, "remaining", 1),
                    false, _ => { }, () => 0, _ => throw new InvalidOperationException("寻找队伍不能计为挑战。"),
                    () => new(2026, 11, 27, 20, 32, 0, TimeSpan.FromHours(8)));
                long initialOcr = ocr.Submissions;
                var result = await Run(flow, flow.Completion, ScrollingTeamList(repository, activity), false);
                if (activity == "family-abyss-scroll-refresh" && ocr.Submissions != initialOcr)
                    throw new InvalidOperationException("纯列表的查找、横滑与刷新使用了 OCR。");
                return result;
            }
            case "family-abyss-home-fallback":
            {
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    true, _ => { }, () => 0, _ => { }, () => new(2026, 11, 27, 21, 5, 0, TimeSpan.FromHours(8)));
                return await Run(flow, flow.Completion, [
                    new(recent + "000000-home-home.png", 1010, 450),
                    new("tests/fixtures/evidence/2026-11-16/daily-exploration/172909-family-after-load.png", 640, 650),
                    new("tests/fixtures/runtime/frame-worker/20261123-135921-abyss/1795413672601709200.png", 1080, 361),
                    new(abyss + "lobby.png", 1141, 435),
                    new("tests/fixtures/evidence/2026-11-27/daily-exploration/194034-abyss152-adventure.png", 870, 68, 28),
                    new("tests/fixtures/evidence/2026-11-27/daily-exploration/203713-abyss152-previous-round.png")], false);
            }
            case "family-abyss-kicked-rejoin":
            case "family-abyss-kicked-only-team":
            {
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                const string oldListing = family + "195857-abyss152-teamlisting.png";
                const string empty = family + "194047-abyss152-teams.png";
                const string oldRoom = family + "200008.png";
                const string newListing = family + "203308-abyss152-explore-list.png";
                const string newRoom = family + "203245-abyss152-backroom.png";
                bool onlyTeam = activity == "family-abyss-kicked-only-team";
                bool rejoined = false;
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 41, "remaining", 1),
                    false, message => rejoined |= message.Contains(onlyTeam ? "第 41 层队伍，剩余可失败 5 次，等待开战"
                        : "第 47 层已准备，等待族员队长开战"), () => 0,
                    _ => throw new InvalidOperationException("被移出或重新入队不能计为挑战。"),
                    () => new(2026, 11, 27, 20, 32, 0, TimeSpan.FromHours(8)));
                var steps = new List<ReplayStep>
                {
                    new(oldListing, 548, 665),
                    new(oldRoom, 895, 666),
                    new(cards + "five-purple-one-yellow.png", 1220, 45),
                    // Replace the ready-state footer with the real Ready button, then simulate server-side removal.
                    new(oldRoom, 1104, 663, 20, ShowReady)
                };
                if (onlyTeam)
                {
                    // A simulated single-button notice over the recorded lobby, with the message hidden.
                    steps.Add(new(empty, 640, 527, 20, image =>
                    {
                        const string dialog = family + "195848-abyss152-leave-captain.png";
                        image.ConvertTo(image, -1, .27);
                        CopyArea(dialog, new(0, 249, 1280, 220), image, 0, 249);
                        Cv2.Rectangle(image, new Rect(460, 340, 360, 71), Scalar.Black, -1);
                        CopyArea(dialog, new(704, 489, 228, 78), image, 526, 489);
                    }));
                    steps.Add(new(oldListing, 548, 665));
                    steps.Add(new(oldRoom, 1104, 663, 20, ShowReady));
                    steps.Add(new(oldRoom));
                }
                else
                {
                    steps.Add(new(family + "194034-abyss152-adventure.png", 865, 565,
                        Compose: image => Cv2.Rectangle(image, new Rect(802, 550, 124, 32), Scalar.Black, -1)));
                    steps.Add(new(empty, 145, 685));
                    steps.Add(new(newListing, 948, 665, 8, image =>
                    {
                        // Compose the two recorded team cards side by side, with the original team first.
                        var tile = new Rect(205, 607, 393, 113);
                        CopyArea(newListing, tile, image, 605, 607);
                        CopyArea(oldListing, tile, image, 205, 607);
                    }));
                    steps.Add(new(newRoom, 895, 666));
                    steps.Add(new(cards + "mixed-shield-equipped.png", 1220, 45));
                    steps.Add(new(newRoom, 1104, 663, 20));
                    steps.Add(new(newRoom));
                }
                return await Run(flow, flow.Completion, steps.ToArray(), false, () => rejoined, finalTimeoutSeconds: 6);

                void ShowReady(Mat image) => CopyArea(newRoom, new(962, 625, 304, 67), image, 962, 625);

                void CopyArea(string file, Rect area, Mat image, int x, int y)
                {
                    using var source = Cv2.ImRead(Path.Combine(repository, file));
                    using var region = new Mat(source, area);
                    using var target = new Mat(image, new Rect(x, y, area.Width, area.Height));
                    region.CopyTo(target);
                }
            }
            case "family-abyss-team-timeout":
            {
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                const string ready = family + "200008.png";
                var wall = new DateTimeOffset(2026, 11, 27, 20, 1, 0, TimeSpan.FromHours(8));
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2), false,
                    message => { if (message.Contains("等待开战")) wall = wall.AddSeconds(61); },
                    () => 0, _ => throw new InvalidOperationException("等队不计为挑战。"), () => wall);
                return await Run(flow, flow.Completion, [
                    new(family + "195857-abyss152-teamlisting.png", 548, 665),
                    new(ready, 907, 685, 35),
                    new(cards + "five-purple-one-yellow.png", 1220, 45),
                    new(ready, 47, 45),
                    new(family + "195848-abyss152-leave-captain.png", 817, 527),
                    new(family + "195857-abyss152-teamlisting.png", 145, 685),
                    new(family + "200223-abyss152-post-rank.png")], false);
            }
            case "family-abyss-existing-attempts":
            {
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                int count = 0;
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "completed", 3),
                    false, _ => { }, () => count, _ => throw new InvalidOperationException("查看宝箱不能登记挑战。"),
                    () => new(2026, 11, 27, 20, 33, 0, TimeSpan.FromHours(8)), n => count = n);
                var result = await Run(flow, flow.Completion, [
                    new(family + "195857-abyss152-teamlisting.png", 1100, 72, 24),
                    new(family + "203321-abyss152-chest-preview.png", 65, 360),
                    new(family + "195857-abyss152-teamlisting.png", 548, 665),
                    new(family + "200144-abyss152-after-fault.png", 640, 665),
                    new(family + "203308-abyss152-explore-list.png", 1100, 72, 24),
                    new(family + "204326-abyss152-eight-battles-chest.png", 65, 360),
                    new(family + "203308-abyss152-explore-list.png", 548, 665),
                    new(family + "200223-abyss152-post-rank.png")], false);
                if (count != 8) throw new InvalidOperationException("个人观战后丢失结算，没有从7次同步为8次。");
                return new { verified = true, count, result };
            }
            case "family-abyss-rewards":
            {
                const string boxes = "tests/fixtures/experiments/abyss/2026-11-27/";
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    true, _ => { }, () => 3, _ => throw new InvalidOperationException("开箱不能登记挑战。"),
                    () => new(2026, 11, 27, 21, 5, 0, TimeSpan.FromHours(8)));
                return await Run(flow, flow.Completion, [
                    new(family + "194027-abyss152-home.png", 140, 536),
                    new(family + "194034-abyss152-adventure.png", 870, 68, 28),
                    new(boxes + "rank-available.png", 1157, 694, 18),
                    new("tests/fixtures/runtime/family-abyss/20261127-152/200810.png", 640, 642, 21),
                    new(family + "194034-abyss152-adventure.png", 865, 565),
                    new(family + "194047-abyss152-teams.png", 1100, 72, 24),
                    new(boxes + "chest-available.png", 257, 515),
                    new("tests/fixtures/runtime/family-abyss/20261127-152/200810.png", 640, 642, 21),
                    new(boxes + "chest-claimed.png", 65, 360),
                    new(family + "211027-abyss152-post-claim-1.png", 47, 45),
                    new(family + "211023-abyss152-post-claim-0.png", 986, 69, 28),
                    new(family + "203748-abyss152-personal-points.png", 1025, 101),
                    new(family + "211023-abyss152-post-claim-0.png")], true);
            }
            case "family-abyss-rewards-claimed":
            {
                const string frames = "tests/fixtures/runtime/family-abyss/20261127-152/";
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    true, _ => { }, () => 8, _ => throw new InvalidOperationException("开箱不能登记挑战。"),
                    () => new(2026, 11, 27, 21, 8, 0, TimeSpan.FromHours(8)));
                return await Run(flow, flow.Completion, [
                    new(family + "211320-abyss152-restart-home-3.png", 1010, 450),
                    new(family + "211600-abyss152-post21-familyhall-stable.png", 1172, 367),
                    new(family + "211623-abyss152-post21-family-portal.png", 1141, 435),
                    new(family + "211023-abyss152-post-claim-0.png", 875, 70, 28),
                    new(frames + "210808.png", 230, 360),
                    new(family + "211023-abyss152-post-claim-0.png", 865, 552),
                    new(family + "211027-abyss152-post-claim-1.png", 1100, 73, 25),
                    new(family + "211030-abyss152-post-claim-2.png", 65, 360),
                    new(family + "211027-abyss152-post-claim-1.png", 47, 45),
                    new(family + "211023-abyss152-post-claim-0.png", 986, 69, 28),
                    new("tests/fixtures/evidence/2026-11-27/family-abyss/personal-rewards-complete.png", 1025, 101),
                    new(family + "211023-abyss152-post-claim-0.png")], true);
            }
            case "family-abyss-battle-floor":
            {
                const string frames = "tests/fixtures/runtime/family-abyss/20261127-152/";
                var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "floor", 45),
                    false, log.Enqueue, () => 0, _ => { },
                    () => new(2026, 11, 27, 20, 13, 0, TimeSpan.FromHours(8)));
                using var touch = new TouchLoop(new MockTouch());
                await touch.Initialized;
                long sequence = 0;
                await Observe("201215.png", null, 1800);
                await Observe("201313.png", () => log.Any(s => s.Contains("第 45 层战斗中")), 4000);
                if (!log.Any(s => s.Contains("第 45 层战斗中")))
                    throw new InvalidOperationException("房间显示44层，战斗HUD的Lv.240没有复核为45层。");
                return new { verified = true, roomFloor = 44, fightFloor = 45 };

                async Task Observe(string name, Func<bool>? finished, int milliseconds)
                {
                    using var image = Cv2.ImRead(Path.Combine(repository, frames, name));
                    using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
                    Cv2.Flip(rgba, rgba, FlipMode.X);
                    var pixels = new byte[FrameLoop.BufferSize];
                    System.Runtime.InteropServices.Marshal.Copy(rgba.Data, pixels, 0, pixels.Length);
                    long until = Qpc.Now + Qpc.Milliseconds(milliseconds);
                    while (Qpc.Now < until)
                    {
                        if (touch.TryStamp(++sequence, out var frame))
                        {
                            flow.Recognize(frame, pixels);
                            flow.Decide(frame, touch);
                        }
                        if (finished?.Invoke() == true) break;
                        await Task.Delay(17);
                    }
                }
            }
            case "family-abyss-settlement":
            {
                const string result = "tests/fixtures/runtime/family-abyss/20261127-152/200324.png";
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                var keys = new List<string>();
                using var recovery = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    false, _ => { }, () => keys.Count, keys.Add,
                    () => new(2026, 11, 27, 20, 3, 0, TimeSpan.FromHours(8)));
                var route = await Run(recovery, recovery.Completion, [
                    new(family + "200144-abyss152-after-fault.png", 640, 665),
                    new(result, 642, 685), new(result, 642, 685),
                    new(family + "200223-abyss152-post-rank.png")], false);
                if (keys.Count != 1 || !keys[0].EndsWith("/4524156", StringComparison.Ordinal))
                    throw new InvalidOperationException("观战或重复结算帧造成计数错误。");
                return new { verified = true, recorded = keys.Count, route };
            }
            case "family-abyss-card-friday-room":
            {
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                var opening = new DateTimeOffset(2026, 11, 27, 20, 0, 0, TimeSpan.FromHours(8));
                int waiting = 0;
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 41, "remaining", 2),
                    false, message =>
                    {
                        if (message.Contains("第 41 层队伍，剩余可失败 5 次，等待开战"))
                            Interlocked.Increment(ref waiting);
                    }, () => 0, _ => throw new InvalidOperationException("配卡不能计为挑战。"),
                    () => Volatile.Read(ref waiting) == 0 ? opening.AddSeconds(-1) : opening);
                return await Run(flow, flow.Completion, [
                    new(family + "194034-abyss152-adventure.png", 760, 70, 20),
                    new(family + "194105-abyss152-inventory.png", 1145, 370),
                    new(family + "194254-abyss152-quickequip.png", 1220, 45),
                    new(family + "194034-abyss152-adventure.png", 865, 565, 30),
                    new(family + "195857-abyss152-teamlisting.png", 548, 665),
                    // The prepared team waits on this screen until the injected Friday clock reaches 20:00.
                    new(family + "194207-abyss152-deploy.png", 1010, 660),
                    new(family + "200008.png", 895, 666, 6,
                        Compose: image => Cv2.Rectangle(image, new Rect(881, 670, 77, 30), Scalar.Black, -1)),
                    new(cards + "five-purple-one-yellow.png", 1220, 45),
                    new(family + "200008.png")], false, () => Volatile.Read(ref waiting) == 2, finalTimeoutSeconds: 6);
            }
            case "family-abyss-card-covered-room":
            {
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                bool waiting = false;
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 41, "remaining", 2),
                    false, message => waiting |= message.Contains("第 41 层队伍，剩余可失败 5 次，等待开战"),
                    () => 0, _ => throw new InvalidOperationException("退队提示不能计为挑战。"),
                    () => new(2026, 11, 27, 20, 0, 0, TimeSpan.FromHours(8)));
                // An unsolicited leave dialog must be cancelled before the policy can use the room behind it.
                return await Run(flow, flow.Completion, [
                    new(family + "195848-abyss152-leave-captain.png", 462, 525, 12),
                    new(family + "200008.png", 895, 666, 6),
                    new(cards + "five-purple-one-yellow.png", 1220, 45),
                    new(family + "200008.png")], false, () => waiting, finalTimeoutSeconds: 6);
            }
            case "family-abyss-card-prestart":
            {
                bool enteredChallenge = false;
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    false, message => enteredChallenge |= message.Contains("进入家族深渊挑战"), () => 0,
                    _ => throw new InvalidOperationException("备战配卡不能计为挑战。"),
                    () => new(2026, 11, 27, 19, 45, 0, TimeSpan.FromHours(8)));
                return await Run(flow, flow.Completion, [
                    new(cards + "adventure.png", 760, 70, 20),
                    new(cards + "empty.png", 1145, 370),
                    new(cards + "six-white.png", 1220, 45),
                    new(cards + "adventure.png", 865, 565, 30),
                    new(cards + "room.png")], false, () => enteredChallenge);
            }
            case "family-abyss-card-slow-frames":
            case "family-abyss-card-attempt-drop":
            {
                bool delayed = activity == "family-abyss-card-slow-frames";
                bool waitingWithFour = false;
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    false, message => waitingWithFour |= message.Contains("剩余可失败 4 次，等待开战"), () => 0,
                    _ => throw new InvalidOperationException("配卡不能计为挑战。"),
                    () => new(2026, 11, 27, 20, 10, 0, TimeSpan.FromHours(8)));
                // Both room frames are floor 41. Only the remaining attempt count changes.
                return await Run(flow, flow.Completion, [
                    new(cards + "room.png", 906, 670, 20),
                    new(cards + "mixed-shield-in-stock.png", 1220, 45),
                    new(cards + "room4.png", 906, 670, 20),
                    new(cards + "mixed-shield-in-stock.png", 105, 565, 12),
                    new(cards + "detail.png", 920, 570, 12, ExpireFirstPress: delayed),
                    new(cards + "select-shield-slot.png", 329, 205, 12, ExpireFirstPress: delayed),
                    new(cards + "mixed-shield-equipped.png", 1220, 45),
                    new(cards + "room4.png")], false, () => waitingWithFour, finalTimeoutSeconds: 6,
                    delayCardFrames: delayed);
            }
            case "family-abyss-card-stock-exhausted":
            {
                const string panel = "five-purple-one-yellow.png";
                bool keptPartialLoadout = false, returnedToRoom = false;
                using var flow = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    false, message =>
                    {
                        keptPartialLoadout |= message.Contains("5/6 张可装备卡牌");
                        returnedToRoom |= keptPartialLoadout && message.Contains("等待") && message.Contains("开战");
                    }, () => 0, _ => throw new InvalidOperationException("配卡不能计为挑战。"),
                    () => new(2026, 11, 27, 20, 10, 0, TimeSpan.FromHours(8)));
                return await Run(flow, flow.Completion, [
                    new(cards + "room.png", 906, 670, 20),
                    new(cards + panel, 1050, 565, SwipeEnd: new(250, 565), Compose: Exhausted),
                    new(cards + panel, 250, 565, SwipeEnd: new(1050, 565), Compose: Exhausted),
                    new(cards + panel, 1050, 565, SwipeEnd: new(250, 565), Compose: Exhausted),
                    new(cards + panel, 250, 565, SwipeEnd: new(1050, 565), Compose: Exhausted),
                    new(cards + panel, 1220, 45, Compose: Exhausted),
                    new(cards + "room.png")], false, () => returnedToRoom, finalTimeoutSeconds: 6);

                static void Exhausted(Mat image)
                {
                    Cv2.Rectangle(image, new Rect(442, 111, 191, 212), Scalar.Black, -1);
                    Cv2.Rectangle(image, new Rect(0, 451, 1280, 269), new Scalar(131, 86, 103), -1);
                }
            }
            case "family-abyss-quiet-room":
            case "family-abyss-preparation":
            {
                const string family = "tests/fixtures/evidence/2026-11-27/daily-exploration/";
                var log = new System.Collections.Concurrent.ConcurrentQueue<string>();
                long started = 0, initialReads = 0;
                bool measure = activity == "family-abyss-quiet-room";
                void Record(string message)
                {
                    log.Enqueue(message);
                    if (!measure || !message.Contains("第 41 层队伍，剩余可失败 5 次，等待开战") ||
                        Volatile.Read(ref started) != 0) return;
                    initialReads = ocr.Submissions;
                    Volatile.Write(ref started, Qpc.Now);
                }
                using var activityPolicy = new FamilyAbyssChallenge(assets, ocr, new(0, 0, 0, 1, "remaining", 2),
                    false, Record, () => 0, _ => throw new InvalidOperationException("Waiting was counted as combat."),
                    () => new(2026, 11, 27, 19, 45, 0, TimeSpan.FromHours(8)));
                var result = await Run(activityPolicy, activityPolicy.Completion, [
                    new(family + "194027-abyss152-home.png", 140, 536),
                    new(cards + "adventure.png", 760, 70, 20),
                    new(cards + "empty.png", 1145, 370),
                    new(cards + "six-white.png", 1220, 45),
                    new(cards + "adventure.png", 865, 565, 30),
                    new(family + "194047-abyss152-teams.png", 145, 685),
                    new(family + "194145-abyss152-auto.png", 808, 528),
                    new(family + "194739-abyss152-waitroom.png", 47, 45),
                    new(family + "195848-abyss152-leave-captain.png", 817, 527),
                    new(family + "195857-abyss152-teamlisting.png", 548, 665),
                    new(family + "194152-abyss152-room.png")], false, () =>
                        measure
                            ? Volatile.Read(ref started) is > 0 and var since && Qpc.Now - since >= Qpc.Milliseconds(4200)
                            : log.Any(message => message.Contains("第 41 层队伍，剩余可失败 5 次，等待开战")),
                    finalTimeoutSeconds: measure ? 14 : 6);
                if (!measure) return result;
                long repeated = ocr.Submissions - initialReads;
                if (repeated is < 1 or > 2)
                    throw new InvalidOperationException($"Quiet room produced {repeated} OCR reads in 4.2 seconds.");
                return new { verified = true, repeated, windowMs = 4200, result };
            }
            case "abyss":
                using (var preparation = new AbyssPreparation(assets, ocr))
                    return await Run(preparation, preparation.Completion, [
                        new(recent + "000000-home-home.png", 1010, 450),
                        new("tests/fixtures/runtime/frame-worker/20261123-135921-abyss/1795413672601709200.png", 1080, 361),
                        new(abyss + "lobby.png", 1141, 435),
                        new(abyss + "dungeons.png", 415, 565),
                        new(abyss + "select.png", 494, 441),
                        new(abyss + "rewards.png", 984, 201),
                        new(abyss + "select.png", 1067, 444),
                        new(abyss + "worker-first.png", 640, 633),
                        new(abyss + "repeat-stall-after-settlement.png", 494, 441),
                        new(abyss + "worker-reward.png", 984, 201),
                        new(abyss + "repeat-stall-after-settlement.png", 1067, 444),
                        new(abyss + "run-40.png", 640, 633),
                        new(abyss + "repeat-stall-after-settlement.png", 494, 441),
                        new(abyss + "sequential-checkpoint.png", 984, 201),
                        new(abyss + "repeat-stall-after-settlement.png", 1067, 444),
                        new(abyss + "worker-battle.png")], false);
            case "abyss-claims":
                using (var preparation = new AbyssPreparation(assets, ocr))
                {
                    var route = AbyssClaimFixtures(abyss, recent + "000000-home-home.png");
                    var result = await Run(preparation, preparation.Completion, route, true);
                    return new { verified = true, fixture = "composited reward states for three dungeons", result };
                }
            case "abyss-full":
                const string live = "tests/fixtures/runtime/frame-worker/20261123-140950-abyss/";
                using (var preparation = new AbyssPreparation(assets, ocr))
                    return await Run(preparation, preparation.Completion, [
                        new(live + "1795414192156036400.png", 290, 605),
                        new(live + "1795414192634180100.png", 494, 441),
                        new(live + "1795414193129369300.png", 984, 201),
                        new(live + "1795414194145537200.png", 655, 605),
                        new(live + "1795414194646276500.png", 494, 441),
                        new(live + "1795414195648527000.png", 984, 201),
                        new(live + "1795414196146692800.png", 1027, 605),
                        new(live + "1795414197150122000.png", 494, 441),
                        new(live + "1795414197653879700.png", 984, 201),
                        new(live + "1795414198647616700.png", 42, 43),
                        new(live + "1795414200182544800.png", 52, 56),
                        new(live + "1795414201668157500.png", 90, 65),
                        // The last sampled home frame is still animating its bottom controls.
                        new(recent + "000000-home-home.png")], true);
            default:
                throw new ArgumentException($"Unknown settlement recording: {activity}");
        }

        ActivityPluginFile<T>? LoadPlugin<T>(string id, ref T factory) where T : Delegate
        {
            if (plugin is null) return null;
            string? status = null;
            var file = new ActivityPluginFile<T>(id, plugin, message => status = message);
            T resolved = file.Resolve(factory);
            if (resolved == factory)
            {
                file.Dispose();
                throw new InvalidOperationException(status ?? $"Could not load {id} from {plugin}.");
            }
            factory = resolved;
            return file;
        }

        async Task<object> Run(IFramePolicy policy, Task completion, ReplayStep[] steps, bool expectCompletion,
            Func<bool>? finalState = null, int finalTimeoutSeconds = 3, bool delayCardFrames = false)
        {
            var frames = steps.Select(step =>
            {
                using var image = Cv2.ImRead(Path.Combine(repository, step.File));
                if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height)
                    throw new InvalidDataException(step.File);
                step.Compose?.Invoke(image);
                using var rgba = new Mat();
                Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
                Cv2.Flip(rgba, rgba, FlipMode.X);
                var pixels = new byte[FrameLoop.BufferSize];
                System.Runtime.InteropServices.Marshal.Copy(rgba.Data, pixels, 0, pixels.Length);
                return pixels;
            }).ToArray();
            var recording = new ReplayDevice(steps, frames);
            using var touch = new TouchLoop(recording);
            long initialOcr = ocr.Submissions;
            IFrameSource source = delayCardFrames
                ? new DelayedCardFrames(recording, frames, Array.FindIndex(steps, s => s.File == cards + "detail.png"))
                : recording;
            using var loop = new FrameLoop(source, policy, touch);
            int last = steps.Length - 1;
            long[] startTimes = new long[last];
            for (int i = 0; i < last; i++)
            {
                startTimes[i] = Qpc.Now;
                var until = DateTime.UtcNow.AddSeconds(steps[i].WaitSeconds);
                while (recording.Index == i && DateTime.UtcNow < until && !completion.IsCompleted &&
                    loop.Fault is null && touch.Fault is null)
                    await Task.Delay(25);
                if (recording.Index == i)
                    throw new InvalidOperationException($"Replay stopped on {steps[i].File} waiting for ({steps[i].X},{steps[i].Y}).",
                        loop.Fault ?? touch.Fault ?? completion.Exception);
                if (Qpc.Now - startTimes[steps[i].MinimumFromStep ?? i] < Qpc.Milliseconds(steps[i].MinimumSeconds * 1000))
                    throw new InvalidOperationException($"Room {steps[i].File} was left too early.");
            }
            if (expectCompletion)
            {
                try { await completion.WaitAsync(TimeSpan.FromSeconds(8)); }
                catch (TimeoutException error)
                {
                    throw new InvalidOperationException($"Replay did not finish on {steps[last].File}.",
                        loop.Fault ?? touch.Fault ?? error);
                }
            }
            if (finalState is not null)
            {
                var until = DateTime.UtcNow.AddSeconds(finalTimeoutSeconds);
                while (!finalState() && DateTime.UtcNow < until)
                    await Task.Delay(20);
                if (!finalState())
                    throw new InvalidOperationException($"Expected activity state after {steps[last].File}.");
            }
            if (completion.IsCompleted != expectCompletion)
                throw new InvalidOperationException($"Unexpected completion after {steps[last].File}.");
            await touch.Pause();
            if ((loop.Fault ?? touch.Fault) is { } fault)
                throw new InvalidOperationException($"Unexpected device action on {steps[recording.Index].File}.", fault);
            if (recording.ExpiredPresses != steps.Count(step => step.ExpireFirstPress))
                throw new InvalidOperationException("The expected expired press was not exercised.");
            return new { verified = true, activity, actions = last, expiredPresses = recording.ExpiredPresses,
                ocrRequests = ocr.Submissions - initialOcr, completed = expectCompletion, final = steps[last].File };
        }
    }
}
