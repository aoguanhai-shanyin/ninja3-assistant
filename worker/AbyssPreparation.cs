using System.Collections.Immutable;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class AbyssPreparation(string assets, OcrQueue ocr) : IAbyssPreparation
{
    public static IAbyssPreparation Create(string assets, OcrQueue ocr) =>
        new AbyssPreparation(assets, ocr);

    private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true, reverseBounty: true, abyssResult: true);
    private readonly AbyssVision vision = new(new BountyBattleReader(assets));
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
    private long castAt;
    private long weaponsAt;
    private long jumpAt;
    private int nextDungeon;
    private int? challenge;
    private int zeroResults, completedRounds;
    private bool inRound;
    private bool leaving;
    private bool finished;
    private bool resultRecorded;
    private bool movedAcrossCourtyard;
    private string deferredReason = "深渊备战连续两场贡献为零，今日暂缓。";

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
        if (Completion.IsCompleted)
            return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            request = null;
            progressAt = now;
        }
        if (screen.Phase != previous)
        {
            previous = screen.Phase;
            touch.ChangeScene(frame);
            return;
        }
        if (screen.Phase == AbyssPhase.Battle && !leaving)
        {
            inRound = true;
            progressAt = now;
            ScreenPoint? spell = screen.Ninjutsu ?? (now - castAt >= Qpc.Milliseconds(850) ? screen.VisibleNinjutsu : null);
            if (spell is { } skill && now - castAt >= Qpc.Milliseconds(320) && screen.Tap(skill, touch, holdMs: 20))
                castAt = now;
            if (screen.Weapons is { Length: > 0 } weapons && now - weaponsAt >= Qpc.Milliseconds(320) && UseWeapons(weapons))
                weaponsAt = now;
            if (screen.Jump && now - jumpAt >= Qpc.Milliseconds(650) && screen.Tap(new(1085, 625), touch, finger: 5, holdMs: 25))
                jumpAt = now;
            return;
        }
        if (now - progressAt > Qpc.Milliseconds(35_000))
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
            if (finished || NeedsRetry)
                completion.TrySetResult();
            else
                completion.TrySetException(new ActivityDeferredTodayException(deferredReason));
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
            if (inRound && screen.FreeRelay is { } relay && Tap(relay))
                castAt = weaponsAt = jumpAt = 0;
            return;
        }
        if (screen.Phase == AbyssPhase.Preparation && screen.Dungeon is { } dungeon)
        {
            inRound = false;
            if (leaving || nextDungeon == AbyssScreen.DungeonTabs.Length)
            {
                if (Tap(screen.BackToAdventure))
                {
                    leaving = true;
                    finished = nextDungeon == AbyssScreen.DungeonTabs.Length;
                }
                return;
            }
            if (dungeon != nextDungeon)
            {
                Tap(AbyssScreen.DungeonTabs[nextDungeon]);
                return;
            }
            if (challenge == dungeon)
            {
                if (Tap(screen.StartChallenge, 1200))
                {
                    inRound = true;
                    resultRecorded = false;
                    challenge = null;
                    castAt = weaponsAt = jumpAt = 0;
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
            if (rewards.All(state => state != AbyssReward.Unknown) && Tap(screen.CloseRewardPanel))
            {
                if (rewards.All(state => state == AbyssReward.Claimed))
                {
                    nextDungeon++;
                    zeroResults = completedRounds = 0;
                }
                else if (zeroResults >= 2)
                    leaving = true;
                else if (completedRounds >= 3)
                    leaving = NeedsRetry = true;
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
            if (OcrLabels.FindStable(result.Words, evidence, bgra, "^[0-9]+", ResultScore) is { } score &&
                int.TryParse(score.Text, out int value))
                zeroResults = value == 0 ? zeroResults + 1 : 0;
            inRound = false;
            completedRounds++;
            resultRecorded = true;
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
            foreach (var hit in OcrLabels.Find(result!.Words, "备战副本", new(0, 0, source.Width * 3, source.Height * 3)))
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
                    nextDungeon++;
                    zeroResults = completedRounds = 0;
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

        bool UseWeapons(ScreenPoint[] weapons)
        {
            long expires = frame.CapturedAt + Qpc.Milliseconds(200);
            var steps = ImmutableArray.CreateBuilder<TouchStep>(weapons.Length);
            for (int i = 0; i < weapons.Length; i++)
            {
                long due = now + Qpc.Milliseconds(37 * i);
                long release = due + Qpc.Milliseconds(32);
                if (release > expires)
                    break;
                var weapon = weapons[i];
                steps.Add(new(weapon.X, weapon.Y, due, due + Qpc.Milliseconds(12), release, i == 0, 20));
            }
            return steps.Count > 0 && touch.Submit(new(frame, now, expires, 4, false, steps.ToImmutable()));
        }

        bool Tap(ScreenPoint? control, int wait = 700)
        {
            if (control is not { } point || !screen.Tap(point, touch))
                return false;
            nextTap = now + Qpc.Milliseconds(wait);
            progressAt = now;
            return true;
        }
    }

    public void Dispose()
    {
        familySign.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        vision.Dispose();
        reader.Dispose();
    }
}
