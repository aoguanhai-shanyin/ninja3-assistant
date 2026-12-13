using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class TrainingProbe(string assets, OcrQueue ocr, Action<string> report,
    Action<object>? combatReport = null, bool stopAtSetup = false, IFramePolicy? battlePolicy = null)
    : ITrainingProbe, IHighestTrainingSettings
{
    public static ITrainingProbe Create(string assets, OcrQueue ocr, Action<string> report,
        Action<object>? combatReport, bool stopAtSetup, IFramePolicy? battlePolicy) =>
        new TrainingProbe(assets, ocr, report, combatReport, stopAtSetup, battlePolicy);

    private readonly GameScreenReader reader = new(assets, navigation: true, reverseBounty: true,
        bountyBoard: true, dailyBounty: true);
    private readonly BountyBattleReader battle = new(assets, readGroundCoins: combatReport is not null);
    private readonly BattleMovement movement = new();
    private readonly BountyBattle practice = new();
    private FrameStamp firstCombat, lastCombat;
    private long combatFrames;
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private HayabusaTrialView? priorRound;
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    private BountyBattleScreen combat;
    private GameScene previous;
    private FrameStamp? request;
    private long started;
    private long entered;
    private long skated;
    private long nextAction;
    private int acceptedGround;
    private int hallMoves;
    private bool stopped;
    private enum SettingsStep { NeedCard, Opening, Confirming, Closing, Verified }
    private Action<string>? settingsProof;
    private SettingsStep settingsStep;
    private long settingsOpened;
    private bool? settingsPanel;

    public Task Completion => completion.Task;
    public void RequireHighestSettings(Action<string> evidence) => settingsProof = evidence;
    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        if (entered != 0)
        {
            if (battlePolicy is not null)
            {
                battlePolicy.Recognize(frame, pixels);
                return;
            }
            GameScreenReader.CopyUpright(pixels, rgba);
            combat = battle.Read(frame, rgba);
            return;
        }
        GameScreenReader.CopyUpright(pixels, rgba);
        if (settingsProof is not null)
        {
            settingsPanel = ReadHighestSettings(rgba);
            if (settingsPanel.HasValue)
            {
                screen = new(frame, GameScene.TrainingSetup);
                return;
            }
        }
        if (reader.ReadHall(rgba))
        {
            screen = new(frame, GameScene.Hall);
            return;
        }
        screen = reader.ReadUpright(frame, rgba);
        var exit = battlePolicy is null ? reader.LeavePracticeResult(rgba) : GameScreenReader.PracticeResultExit(rgba);
        if (exit is { } back && (battlePolicy is null || (priorRound ??= new(assets)).Settlement(rgba).HasValue))
        {
            screen = new(frame, GameScene.Settlement, Back: back);
            return;
        }
        if (entered == 0 && screen.Scene is not (GameScene.TrainingSetup or GameScene.Login or GameScene.Home))
            screen = reader.DailyBountyScreen(screen);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        if (entered != 0 && battlePolicy is not null)
        {
            battlePolicy.Decide(frame, touch);
            return;
        }
        long now = Qpc.Now;
        if (started == 0)
            started = now;
        if ((entered == 0 && now - started > Qpc.Milliseconds(180_000)) ||
            (entered != 0 && combatFrames == 0 && now - entered > Qpc.Milliseconds(45_000)))
        {
            completion.TrySetException(new InvalidOperationException("未确认训练所开场和滑步过程。"));
            return;
        }
        if (entered != 0)
        {
            if (combatReport is not null)
            {
                if (combat.Active)
                {
                    if (combatFrames == 0)
                    {
                        firstCombat = frame;
                        touch.MeasureImmediateFrom(frame);
                        report("combat-started");
                    }
                    combatFrames++;
                    lastCombat = frame;
                }
                practice.Update(combat, touch);
                // A timing sample can finish while a long training fight is still active.
                if (combatFrames > 1 && (lastCombat.CapturedAt - firstCombat.CapturedAt >= Qpc.Milliseconds(90_000) ||
                    now - lastCombat.CapturedAt >= Qpc.Milliseconds(4000)))
                {
                    double seconds = System.Diagnostics.Stopwatch.GetElapsedTime(firstCombat.CapturedAt, lastCombat.CapturedAt).TotalSeconds;
                    combatReport(new { seconds, captureHz = (lastCombat.Sequence - firstCombat.Sequence) / seconds,
                        recognitionHz = (combatFrames - 1) / seconds, immediateLatency = touch.MeasuredImmediate() });
                    completion.TrySetResult();
                }
                return;
            }
            if (skated != 0)
            {
                if (!stopped && (combat.Terrain != BountyTerrain.Ground ||
                    now - skated >= Qpc.Milliseconds(1500)))
                {
                    movement.Stop(frame, touch);
                    stopped = true;
                    report("movement-revoked");
                }
                if (stopped && now - skated >= Qpc.Milliseconds(2300))
                    completion.TrySetResult();
                return;
            }
            if (combat.Terrain != BountyTerrain.Ground)
            {
                acceptedGround = 0;
                return;
            }
            if (++acceptedGround >= 2 && movement.GroundSkate(frame, touch))
            {
                skated = now;
                report("movement-submitted");
            }
            return;
        }
        if (settingsProof is not null)
        {
            if (settingsStep is SettingsStep.Opening or SettingsStep.Confirming or SettingsStep.Closing &&
                now - settingsOpened > Qpc.Milliseconds(10_000))
            {
                completion.TrySetException(new InvalidOperationException("未能打开并确认训练所关卡参数面板。"));
                return;
            }
            if (settingsPanel is { } highest)
            {
                if (now < nextAction) return;
                if (settingsStep is SettingsStep.NeedCard or SettingsStep.Verified)
                {
                    // An already-open panel has no confirmed SS+ card behind it yet.
                    settingsStep = SettingsStep.NeedCard;
                    Tap(new(1065, 98));
                    return;
                }
                if (settingsStep == SettingsStep.Opening || !highest)
                {
                    using var picture = rgba.CvtColor(ColorConversionCodes.RGBA2BGR);
                    Cv2.ImEncode(".png", picture, out byte[] png);
                    settingsProof(Convert.ToBase64String(png));
                    if (!highest)
                    {
                        completion.TrySetException(new InvalidOperationException("关卡参数不符合攻击 140%、生命 300%、双倍时间和 SS+ 六星，已终止本局。"));
                        return;
                    }
                    settingsStep = SettingsStep.Confirming;
                }
                if (Tap(new(640, 630))) settingsStep = SettingsStep.Closing;
                return;
            }
            if (settingsStep is SettingsStep.Opening or SettingsStep.Confirming) return;
            if (settingsStep == SettingsStep.Closing)
            {
                settingsStep = SettingsStep.Verified;
                request = null;
            }
        }
        if (previous != screen.Scene)
        {
            previous = screen.Scene;
            request = null;
            report(screen.Scene.ToString());
            touch.ChangeScene(frame);
            if (stopAtSetup && screen.Is(GameScene.TrainingSetup))
                completion.TrySetResult();
            return;
        }
        if (now < nextAction)
            return;
        if (reader.DeclineTeamInvitation() is { } reject && Tap(reject))
            return;
        if (screen.Is(GameScene.Settlement) && screen.Back is { } exit && Tap(exit))
            return;
        if (screen.Is(GameScene.Home) && Tap(new(865, 600), 1400))
            return;
        if (screen.Is(GameScene.TeamRoom) && Tap(new(65, 50)))
            return;
        if (screen.Is(GameScene.BountyMenu) && Tap(new(930, 400), 1300))
            return;
        if (screen.Is(GameScene.DailyBounty) && Tap(new(65, 50)))
            return;
        if (screen.Is(GameScene.Hall) && reader.FindHallBounty() is { } bounty &&
            Tap(bounty, 1400))
            return;

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(frame, item => request == item.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 1000))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is not null)
        {
            if (screen.Is(GameScene.Settlement) &&
                Find("隼白之(?:影)?", new(300, 295, 140, 51)) is not null &&
                Find("再来一次", new(725, 653, 165, 56)) is not null &&
                GoldButton(rgba, new(421, 653, 147, 49)) >= .7 && Tap(new(495, 679), 1400))
                return;
            if (screen.Is(GameScene.TrainingSetup) &&
                FindHayabusaTraining(result.Words, evidence, bgra, rgba) is { } practice)
            {
                if (settingsProof is not null && settingsStep == SettingsStep.NeedCard)
                {
                    if (Tap(new(1205, 48)))
                    {
                        settingsOpened = now;
                        settingsStep = SettingsStep.Opening;
                    }
                }
                else if ((settingsProof is null || settingsStep == SettingsStep.Verified) && Tap(practice))
                {
                    entered = now;
                    report("training-entered");
                }
                return;
            }
            if (screen.Is(GameScene.BountyOrders) &&
                Find("训[练練][所听]", new(970, 55, 130, 60)) is { } facility &&
                Tap(new(facility.Center.X, 55), 1300))
                return;
            if (reader.IsHall())
            {
                if (Find("训[练練][所听]", new(0, 95, 1280, 180)) is { } link &&
                    Tap(new(link.Center.X, 390), 1400))
                    return;
                if (hallMoves < 6 && screen.BrowseHall(touch, moveLeft: hallMoves < 3))
                {
                    hallMoves++;
                    nextAction = now + Qpc.Milliseconds(1100);
                    report($"hall-swipe-{hallMoves}");
                    return;
                }
                if (hallMoves >= 6)
                {
                    completion.TrySetException(new InvalidOperationException("集会所未确认悬赏令或训练所入口。"));
                    return;
                }
            }
            if (Find("离开队伍|退出队伍", new(480, 330, 350, 76)) is not null &&
                Find("确定", new(720, 470, 210, 90)) is { } leave && Tap(leave.Center))
                return;

            OcrLabels.Hit? Find(string pattern, Rect area)
            {
                var hits = OcrLabels.Find(result.Words, pattern, area);
                return hits.Length == 1 && (OcrLabels.SameGlyphs(evidence, bgra, hits[0].Bounds, 8) ||
                    OcrLabels.SameGlyphs(evidence, bgra, hits[0].Bounds, 5, dark: true)) ? hits[0] : null;
            }
        }
        if (request is null)
        {
            bgra.CopyTo(evidence);
            ocr.Submit(frame, "training", bgra);
            request = frame;
        }

        bool Tap(ScreenPoint point, int delay = 680)
        {
            if (!screen.TapAt(point, touch, holdMs: 70))
                return false;
            nextAction = now + Qpc.Milliseconds(delay);
            return true;
        }
    }

    internal static ScreenPoint? FindHayabusaTraining(OcrQueue.Word[] words, Mat evidence, Mat current, Mat rgba)
    {
        var titles = OcrLabels.Find(words, @"(?<![A-Z+])SS\+级隼白之影", new(0, 175, rgba.Width, 50));
        if (titles.Length != 1)
            return null;
        var title = titles[0];
        int x = title.Center.X;
        // A fully visible card is 248 px wide. OCR can concatenate words from adjacent cards.
        if (title.Bounds.Width > 248 || x < 62 || x + 62 > rgba.Width ||
            !OcrLabels.SameGlyphs(evidence, current, title.Bounds, dark: true))
            return null;
        double gold = GoldButton(rgba, new(x - 62, 484, 124, 38));
        double dark = WeekendVision.Share(rgba, new(x - 47, 489, 94, 26), static p =>
            p.Item0 < 158 && p.Item1 < 115 && p.Item2 < 70);
        return gold >= .6 && dark is >= .08 and <= .4 ? new(x, 503) : null;
    }

    internal static bool? ReadHighestSettings(Mat rgba)
    {
        // Fixed header ink, both upper strokes of its white X, and the gold confirmation button.
        if (WeekendVision.Share(rgba, new(560, 119, 164, 30), static p =>
                p.Item0 is > 85 and < 150 && p.Item1 < 88 && p.Item2 < 55, 2) < .20 ||
            GoldButton(rgba, new(595, 610, 90, 40)) < .60 ||
            !White(new(1041, 76, 10, 10)) || !White(new(1077, 79, 10, 10)))
            return null;
        return Selected(588, 283) && Selected(588, 443) && Selected(367, 552) && Selected(584, 552);

        bool White(Rect area) => WeekendVision.Share(rgba, area, static p =>
            p.Item0 > 235 && p.Item1 > 235 && p.Item2 > 235) >= .55;
        bool Selected(int x, int y) =>
            WeekendVision.Share(rgba, new(x - 2, y - 2, 5, 5), static p =>
                p.Item0 is > 160 and < 210 && p.Item1 < 112 && p.Item2 < 45) >= .75 &&
            GoldButton(rgba, new(x + 20, y - 15, 126, 30)) >= .6;
    }

    private static double GoldButton(Mat rgba, Rect bounds) => WeekendVision.Share(rgba, bounds, static p =>
        p.Item0 >= 215 && p.Item1 >= 145 && p.Item2 <= 175 && p.Item0 - p.Item2 >= 60);

    public void Dispose()
    {
        priorRound?.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        battle.Dispose();
        reader.Dispose();
    }
}
