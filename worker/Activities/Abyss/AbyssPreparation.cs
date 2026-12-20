using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class AbyssPreparation(string assets, OcrQueue ocr) : IAbyssPreparation, IDeferredActivityHandoff
{
    internal enum DungeonDecision { Wait, Cleared, Challenge, SkipZeroContribution, Recheck }

    internal readonly record struct ChallengeEntry(long SubmittedAt, Task<bool>? Receipt, bool Retried = false)
    {
        private bool Pressed => Receipt is { IsCompletedSuccessfully: true } && Receipt.Result;

        internal bool HoldPreparation(long now) => Retried || Receipt is { IsCompleted: false } ||
            Pressed && now - SubmittedAt < Qpc.Milliseconds(4000);

        internal bool TimedOut(AbyssPhase phase, long progressAt, long now) =>
            phase == AbyssPhase.Unknown && Pressed
                ? now - SubmittedAt >= Qpc.Milliseconds(90_000)
                : now - progressAt > Qpc.Milliseconds(35_000);
    }

    internal readonly record struct FreeRelayPress(ScreenPoint Button, long SubmittedAt, Task<bool>? Receipt, int PriorPresses)
    {
        private bool Pressed => Receipt is { IsCompletedSuccessfully: true } && Receipt.Result;
        internal int Delivered => PriorPresses + (Pressed ? 1 : 0);

        // Only the current frame can establish a zero price. A stale selection
        // may be retried once, on the same button, after the game has had time to switch.
        internal bool MaySubmit(ScreenPoint? freeButton, long now) =>
            freeButton.HasValue && Receipt is not { IsCompleted: false } &&
            (Delivered == 0 || Delivered == 1 && freeButton == Button &&
                (!Pressed || now - SubmittedAt >= Qpc.Milliseconds(2500)));
    }

    internal static DungeonDecision ReviewDungeon(AbyssReward[] rewards, int consecutiveZeros, int unreadableResults)
    {
        if (rewards.Any(state => state is AbyssReward.Unknown or AbyssReward.Available))
            return DungeonDecision.Wait;
        if (rewards.All(state => state == AbyssReward.Claimed))
            return DungeonDecision.Cleared;
        if (consecutiveZeros >= 2)
            return DungeonDecision.SkipZeroContribution;
        return unreadableResults >= 2 ? DungeonDecision.Recheck : DungeonDecision.Challenge;
    }

    public static IAbyssPreparation Create(string assets, OcrQueue ocr) =>
        new AbyssPreparation(assets, ocr);

    private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true, reverseBounty: true, abyssResult: true);
    private readonly AbyssVision vision = new(new BountyBattleReader(assets));
    private readonly AbyssDungeonCombat combat = new(assets, preparation: true);
    private const int CoinDungeon = 2;
    // In an explicit review each dungeon is entered once, even if its rewards were already claimed.
    private readonly bool review = Environment.GetCommandLineArgs().Contains("--review-prep-three");
    private readonly bool useCourseAvoidance = !Environment.GetCommandLineArgs().Contains("--review-prep-baseline");
    private bool reviewAwaitingMenu;
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat familySign = new();
    private static readonly Rect FamilyShortcut = new(1036, 320, 78, 88), AdventurePortal = new(1070, 150, 160, 80);
    private static readonly Rect ResultScore = new(615, 266, 170, 53), RewardRead = new(852, 278, 146, 188);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen common;
    private ScreenPoint? decline;
    private AbyssScreen screen;
    private AbyssPhase previous;
    private FrameStamp? request;
    private long generation;
    private long progressAt;
    private long nextTap;
    private int nextDungeon;
    private int? challenge;
    private ChallengeEntry entry;
    private FreeRelayPress relayPress;
    private int zeroResults, unreadableResults, completedRounds;
    private readonly List<int> zeroDungeons = [];
    private bool inRound;
    private bool leaving;
    private bool handoffRequested, yielding;
    public bool Parked { get; private set; }
    public bool IsExtra => false;
    public void RequestHandoff(bool requested) => handoffRequested = requested;
    public void Resume()
    {
        Parked = yielding = leaving = handoffRequested = false;
        movedAcrossCourtyard = false;
    }
    private bool checkedAllDungeons;
    private bool resultRecorded;
    private bool movedAcrossCourtyard;
    private string deferredReason = "深渊备战尚有未达标奖励。";

    public Task Completion => completion.Task;
    public CaptureContext CaptureMode => inRound ? CaptureContext.Combat : CaptureContext.Work;
    public int CaptureRate => CaptureMode == CaptureContext.Combat ? FrameLoop.FullRate : FrameLoop.MenuRate;
    public bool NeedsRetry { get; private set; }
    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        decline = null;
        bool fast = inRound && !leaving && !PresetConfirmation.TeamInviteButtonsVisible(pixels);
        if (fast)
        {
            screen = vision.Read(frame, rgba, inRound: true);
            common = new(frame, GameScene.Unknown);
            // An unrecognized in-round frame can still carry a team invitation, but cannot use menu recognition.
            if (screen.Phase == AbyssPhase.Unknown)
                decline = reader.DeclineTeamInvitation(rgba);
            return;
        }
        common = reader.ReadUpright(frame, rgba);
        decline = reader.DeclineTeamInvitation();
        screen = decline is null ? vision.Read(frame, rgba, inRound && !leaving) : new(frame, AbyssPhase.Unknown);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Completion.IsCompleted || Parked)
            return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            combat.ResetObstacle();
            request = null;
            progressAt = now;
        }
        if (screen.Phase != previous)
        {
            if (entry.Receipt is not null && screen.Phase is not (AbyssPhase.Preparation or AbyssPhase.Unknown))
            {
                entry = default;
                challenge = null;
            }
            previous = screen.Phase;
            combat.ResetObstacle();
            touch.ChangeScene(frame);
            return;
        }
        if (screen.Phase == AbyssPhase.Battle && !leaving)
        {
            if (relayPress.Receipt is not null)
            {
                combat.ResetTimers();
                relayPress = default;
            }
            inRound = true;
            progressAt = now;
            combat.Update(screen, rgba, touch, now, nextDungeon == CoinDungeon, useCourseAvoidance);
            return;
        }
        if (entry.TimedOut(screen.Phase, progressAt, now))
        {
            completion.TrySetException(new InvalidOperationException("未确认深渊备战页面或结算进度。"));
            return;
        }
        if (now < nextTap)
            return;
        if (decline is { } reject && Tap(reject))
            return;
        if (leaving && common.Is(GameScene.Home))
        {
            if (review && nextDungeon == AbyssScreen.DungeonTabs.Length)
                completion.TrySetException(new ActivityDeferredTodayException("备战三副本复盘结束，未写入日常完成。"));
            else if (yielding)
                Parked = true;
            else if (checkedAllDungeons && (zeroDungeons.Count == 0 || NeedsRetry))
                completion.TrySetResult();
            else
                completion.TrySetException(new ActivityDeferredTodayException(checkedAllDungeons && zeroDungeons.Count > 0
                    ? $"副本 {string.Join("、", zeroDungeons)} 连续两局贡献为 0，奖励仍未达标。"
                    : deferredReason));
            return;
        }
        bool inCourtyard = common.Is(GameScene.FamilyHall) && !AbyssVision.AdventureLayout(rgba);
        if (leaving && inCourtyard && common.Back is { } familyBack)
        {
            Tap(familyBack);
            return;
        }
        if (screen.Phase == AbyssPhase.Relay)
        {
            if (inRound && screen.FreeRelay is { } relay && relayPress.MaySubmit(relay, now))
            {
                var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (Tap(relay, pressed: pressed))
                    relayPress = new(relay, now, pressed.Task, relayPress.Delivered);
            }
            return;
        }
        if (screen.Phase == AbyssPhase.Preparation && screen.Dungeon is { } dungeon)
        {
            relayPress = default;
            // The old preparation screen can persist after Start. Only retry the same
            // challenge once, never reopen rewards while the game is switching scenes.
            if (entry.HoldPreparation(now) || entry.Receipt is not null && dungeon != nextDungeon)
                return;
            if (reviewAwaitingMenu)
            {
                reviewAwaitingMenu = false;
                AdvanceDungeon();
            }
            bool stopForHandoff = !review && handoffRequested && !inRound && !leaving &&
                nextDungeon < AbyssScreen.DungeonTabs.Length;
            inRound = false;
            if (stopForHandoff || leaving || nextDungeon == AbyssScreen.DungeonTabs.Length)
            {
                if (Tap(screen.BackToAdventure))
                {
                    leaving = true;
                    yielding |= stopForHandoff;
                    checkedAllDungeons = nextDungeon == AbyssScreen.DungeonTabs.Length;
                }
                return;
            }
            if (dungeon != nextDungeon)
            {
                Tap(AbyssScreen.DungeonTabs[nextDungeon]);
                return;
            }
            if (challenge == dungeon || review)
            {
                var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (Tap(screen.StartChallenge, 1200, pressed))
                {
                    inRound = true;
                    resultRecorded = false;
                    entry = new(now, pressed.Task, Retried: entry.Receipt is not null);
                    combat.ResetTimers();
                }
                return;
            }
            Tap(screen.OpenRewardPanel);
            return;
        }
        if (screen.Phase == AbyssPhase.Rewards && screen.Dungeon is { } rewardTab)
        {
            if (rewardTab != nextDungeon || leaving)
            {
                Tap(screen.CloseRewardPanel);
                return;
            }
            var rewards = AbyssScreen.RewardRows.Select(row => AbyssVision.RewardAt(rgba, row)).ToArray();
            int claim = Array.IndexOf(rewards, AbyssReward.Available);
            if (claim >= 0)
            {
                Tap(screen.CollectReward(claim));
                return;
            }
            var decision = ReviewDungeon(rewards, zeroResults, unreadableResults);
            if (decision != DungeonDecision.Wait && Tap(screen.CloseRewardPanel))
            {
                if (decision == DungeonDecision.Cleared)
                {
                    AdvanceDungeon();
                }
                else if (decision is DungeonDecision.SkipZeroContribution or DungeonDecision.Recheck)
                {
                    if (decision == DungeonDecision.SkipZeroContribution)
                    {
                        zeroDungeons.Add(rewardTab + 1);
                        ProtocolOutput.Publish("status", $"深渊备战副本 {rewardTab + 1} 连续两局贡献为 0，奖励仍未达标，先检查其他副本。");
                    }
                    else
                    {
                        NeedsRetry = true;
                        ProtocolOutput.Publish("status", $"深渊备战副本 {rewardTab + 1} 连续两局未能读取贡献，奖励仍未达标，先检查其他副本。");
                    }
                    AdvanceDungeon();
                }
                else
                    challenge = rewardTab;
                return;
            }
        }
        if (!inRound && common.Is(GameScene.Reward) && common.ConfirmResult is { } reward && Tap(reward))
            return;
        if (!inRound && common.Is(GameScene.Guide) && common.Entry is { } guide && Tap(guide))
            return;
        if (!inRound && common.Find(GameControl.OpenFamilyHall) is { } familyEntrance && Tap(familyEntrance))
        {
            movedAcrossCourtyard = false;
            return;
        }
        // Before a round ends only the result can use OCR; loading and transition frames cannot act on it.
        if (inRound && screen.Phase is not (AbyssPhase.Result or AbyssPhase.Rewards))
            return;
        ScreenPoint? continueAt = null;
        if (screen.Phase == AbyssPhase.Result)
        {
            continueAt = reader.ReadAbyssResultContinue(rgba);
            if (continueAt is null) return;
            if (resultRecorded)
            {
                Tap(continueAt, 1500);
                return;
            }
        }

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, candidate => request == candidate.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 850))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (inCourtyard)
        {
            if (result is { Region: "abyss-shortcut" } && OpenSign(FamilyShortcut, new(1080, 361))) return;
            if (result is { Region: "abyss-portal" })
            {
                if (OpenSign(AdventurePortal, new(1141, 435)) ||
                    FamilyAbyssChallenge.VisibleCourtyardPortal(evidence) &&
                    FamilyAbyssChallenge.VisibleCourtyardPortal(bgra) && Tap(new(1141, 435))) return;
                if (!movedAcrossCourtyard && Tap(new(1172, 367), 1800))
                {
                    movedAcrossCourtyard = true;
                    return;
                }
            }
        }
        if (continueAt is not null && result is { Region: "abyss-result" } && Tap(continueAt, 1500))
        {
            int? contribution = null;
            if (OcrLabels.FindStable(result.Words, evidence, bgra, "^[0-9]+", ResultScore) is { } score &&
                int.TryParse(score.Text, out int value))
                contribution = value;
            zeroResults = contribution == 0 ? zeroResults + 1 : 0;
            unreadableResults = contribution is null ? unreadableResults + 1 : 0;
            inRound = false;
            completedRounds++;
            ProtocolOutput.Publish("status", $"深渊备战副本 {nextDungeon + 1} 第 {completedRounds} 局结算，" +
                (contribution is { } confirmed ? $"贡献 {confirmed}。" : "贡献未识别。"));
            resultRecorded = true;
            if (review) reviewAwaitingMenu = true;
            return;
        }
        if (continueAt is null && result is { Region: "abyss" } && Act(result.Words))
            return;
        if (request is null)
        {
            bgra.CopyTo(evidence);
            if (continueAt is not null)
                ocr.Submit(frame, "abyss-result", bgra, ResultScore);
            else if (inCourtyard)
            {
                bool shortcut = AbyssVision.FamilyShortcutVisible(rgba);
                using var from = new Mat(bgra, shortcut ? FamilyShortcut : AdventurePortal);
                Cv2.Resize(from, familySign, default, 3, 3, InterpolationFlags.Linear);
                ocr.Submit(frame, shortcut ? "abyss-shortcut" : "abyss-portal", familySign);
            }
            else if (screen.Phase == AbyssPhase.Rewards)
                ocr.Submit(frame, "abyss", bgra, RewardRead);
            else
                ocr.Submit(frame, "abyss", bgra);
            request = frame;
        }

        bool OpenSign(Rect source, ScreenPoint point)
        {
            // On Friday the same courtyard route is labelled 深渊挑战. Only the
            // adventure page below can establish whether preparation is still open.
            foreach (var hit in OcrLabels.Find(result!.Words, "备战副本|深[渊淵]挑战", new(0, 0, source.Width * 3, source.Height * 3)))
            {
                Rect b = hit.Bounds;
                Rect glyphs = new(source.X + b.X / 3, source.Y + b.Y / 3,
                    Math.Max(1, b.Width / 3), Math.Max(1, b.Height / 3));
                if (OcrLabels.SameGlyphs(evidence, bgra, glyphs) && Tap(point))
                    return true;
            }
            return false;
        }

        bool Act(OcrQueue.Word[] words)
        {
            if (screen.Phase == AbyssPhase.Rewards && screen.Dungeon == nextDungeon)
            {
                bool AllClaimed() => AbyssScreen.RewardRows.All(y =>
                    AbyssVision.RewardAt(rgba, y) == AbyssReward.Claimed ||
                    Find("已领[取収]?", new(862, y - 20, 120, 41)) is not null);
                if (AllClaimed() && Tap(screen.CloseRewardPanel))
                {
                    AdvanceDungeon();
                    return true;
                }
            }
            if (inRound)
                return false;
            Rect title = new(100, 10, 280, 85), entry = new(315, 526, 207, 85);
            if (Find("深[渊淵]冒[险險]", title) is not null)
            {
                if (leaving)
                    return Tap(new(52, 56));
                if (Find("备战副本", entry) is not null && Find("已开启", entry) is not null)
                    return Tap(new(415, 565));
                if (Find("备战副本", entry) is not null &&
                    Find("未开启|已结束|本周副本.{0,5}结束|[0-9]+[:点].*开启", entry) is not null)
                {
                    if (Tap(new(52, 56)))
                    {
                        leaving = true;
                        deferredReason = "深渊备战当前未开放或本周已结束。";
                    }
                    return true;
                }
            }
            if (inCourtyard)
                return false;
            Rect page = new(0, 0, FrameLoop.Width, FrameLoop.Height);
            if (Find("加入家族", page) is not null && Find("申请加入", page) is not null)
            {
                completion.TrySetException(new ActivityDeferredTodayException("当前角色尚未加入家族，今日暂缓深渊备战。"));
                return true;
            }
            return common.Back is { } back && Tap(back);

            OcrLabels.Hit? Find(string text, Rect bounds)
            {
                foreach (var hit in OcrLabels.Find(words, text, bounds))
                    if (OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 8) ||
                        OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, 5, dark: true))
                        return hit;
                return null;
            }
        }

        bool Tap(ScreenPoint? control, int wait = 700, TaskCompletionSource<bool>? pressed = null)
        {
            if (control is not { } point || !screen.Tap(point, touch, pressed: pressed))
                return false;
            nextTap = now + Qpc.Milliseconds(wait);
            progressAt = now;
            return true;
        }
    }

    private void AdvanceDungeon()
    {
        nextDungeon++;
        challenge = null;
        zeroResults = unreadableResults = completedRounds = 0;
    }

    public void Dispose()
    {
        familySign.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        vision.Dispose();
        combat.Dispose();
        reader.Dispose();
    }
}
