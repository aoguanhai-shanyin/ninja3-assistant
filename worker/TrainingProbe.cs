using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class TrainingProbe(string assets, OcrQueue ocr, Action<string> report,
    Action<object>? combatReport = null, bool stopAtSetup = false, IFramePolicy? battlePolicy = null) : ITrainingProbe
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

    public Task Completion => completion.Task;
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
        if (reader.ReadHall(rgba))
        {
            screen = new(frame, GameScene.Hall);
            return;
        }
        screen = reader.ReadUpright(frame, rgba);
        if (reader.LeavePracticeResult(rgba) is { } back)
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
                GoldButton(new(421, 653, 147, 49)) >= .7 && Tap(new(495, 679), 1400))
                return;
            if (screen.Is(GameScene.TrainingSetup) &&
                Find("隼白之(?:影)?", new(0, 175, 450, 63)) is { } title &&
                TrainingStart(title.Bounds.X + 10) is { } practice && Tap(practice))
            {
                entered = now;
                report("training-entered");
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

        ScreenPoint? TrainingStart(int x)
        {
            if (x < 75)
                return null;
            var button = new Rect(x - 62, 484, 124, 38);
            double gold = GoldButton(button);
            double dark = WeekendVision.Share(rgba, new(x - 47, 489, 94, 26), static p =>
                p.Item0 < 158 && p.Item1 < 115 && p.Item2 < 70);
            return gold >= .6 && dark is >= .08 and <= .4 ? new(x, 503) : null;
        }

        double GoldButton(Rect bounds) => WeekendVision.Share(rgba, bounds, static p =>
            p.Item0 >= 215 && p.Item1 >= 145 && p.Item2 <= 175 && p.Item0 - p.Item2 >= 60);
    }

    public void Dispose()
    {
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        battle.Dispose();
        reader.Dispose();
    }
}
