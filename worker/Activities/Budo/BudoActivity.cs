using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class BudoActivity(string assets, OcrQueue ocr, BudoProgress progress, Action<string> status,
    Func<DateTimeOffset>? clock = null) : IActivityStatus, IDeferredActivityHandoff
{
    public static IActivityStatus Create(string assets, OcrQueue ocr, BudoProgress progress, Action<string> status) =>
        new BudoActivity(assets, ocr, progress, status);

    private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true, arena: true);
    private readonly BountyBattleReader hud = new(assets);
    private readonly BattleKernel combat = new(assets, NinjutsuMode.Brawl, requireBossBar: false);
    private readonly Mat rgba = new(), bgra = new(), evidence = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ActivityHandoff handoff = new();
    private BudoWindow Window => progress.Window;
    private bool Open => Window.Open(clock?.Invoke() ?? DateTimeOffset.UtcNow);
    private BudoGoal? need;
    private BudoView previous, pressed;
    private FrameStamp? request;
    private Task<bool>? receipt;
    private long sequence, generation, nextTap, changed = Qpc.Now;
    private bool entered, queued, fought, relayed, battling, claiming, returning;
    private string? deferred;

    public bool IsExtra => false;
    public bool Parked => handoff.Parked;
    public void RequestHandoff(bool requested) => handoff.Requested = requested;
    public void Resume()
    {
        handoff.Reset();
        returning = entered = false;
        previous = pressed = default;
        changed = Qpc.Now;
    }

    public Task Completion => completion.Task;
    public string CompletionStatus { get; private set; } = "";
    public int CaptureRate => queued ? FrameLoop.FullRate : FrameLoop.MenuRate;
    public CaptureContext CaptureMode => battling ? CaptureContext.Combat : CaptureContext.Work;
    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => GameScreenReader.CopyUpright(pixels, rgba);

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (Parked || Completion.IsCompleted || frame.Sequence <= sequence || !touch.IsCurrent(frame)) return;
        sequence = frame.Sequence;
        if (!CheckPress()) return;
        long now = Qpc.Now;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            previous = default;
            request = null;
            hud.Reset();
            changed = now;
        }
        if (queued)
        {
            var battle = hud.Read(frame, rgba, chargeThroughoutBattle: true);
            if (battle.Active)
            {
                if (!fought) status($"武道大会 · {Window.Group}组已确认战斗，结束后复查参与奖励。");
                battling = fought = true;
                request = null;
                previous = default;
                changed = now;
                combat.Decide(battle, rgba, touch, status);
                return;
            }
            if (battling)
            {
                combat.Stop(frame, touch);
                battling = false;
                touch.ChangeScene(frame);
                return;
            }
        }
        if (now - changed > Qpc.Milliseconds(queued ? 120_000 : 45_000))
        {
            completion.TrySetException(new TimeoutException($"武道大会 · {Window.Group}组未确认页面或奖励变化，保留进度。"));
            return;
        }
        if (now < nextTap) return;
        if (!queued && !returning && !claiming)
        {
            if (!Open) Leave("场次已关闭，未确认的奖励保留。");
            else if (handoff.TryBegin()) returning = true;
        }

        var screen = reader.ReadUpright(frame, rgba);
        BudoView view;
        if (screen.Find(GameControl.OpenDuelArena) is { } home)
        {
            if (queued) { Leave("对局已中断，未确认结算。"); queued = false; }
            if (returning)
            {
                if (handoff.ConfirmHome()) return;
                if (deferred is not null) completion.TrySetException(new ActivityDeferredTodayException(deferred));
                else completion.TrySetResult();
                return;
            }
            view = new(BudoAction.Home, home);
        }
        else if (reader.Match("daily-cleanup/duel-arena-menu") is not null)
        {
            if (queued) return;
            view = returning ? new(BudoAction.Back, new(75, 55)) : new(BudoAction.Duel, BudoPage.Card(reader, rgba));
        }
        else if (claiming && screen.Is(GameScene.Reward) && screen.ConfirmResult is { } dismiss)
            view = new(BudoAction.Dismiss, dismiss);
        else if (entered)
        {
            if (Observe(frame) is not { } read) return;
            view = read;
        }
        else return;

        if (view.Action is BudoAction.Home or BudoAction.Duel or BudoAction.Dismiss) request = null;
        if (view != previous)
        {
            previous = view;
            if (view.Action != BudoAction.Wait && touch.ChangeScene(frame)) generation = frame.Generation + 1;
            return;
        }
        if (view.Action == BudoAction.Wait || view == pressed) return;
        if (view.Action == BudoAction.Blocked)
        {
            if (!queued) Leave("赛事未开放、资格或消耗条件不明确，未继续操作。");
            return;
        }
        if (view.Action is BudoAction.Complete or BudoAction.ClaimOnly)
        {
            returning = true;
            claiming = false;
            CompletionStatus = $"武道大会 · {Window.Group}组" + (view.Action == BudoAction.Complete
                ? "参与奖励已全部领取。" : "淘汰赛仅检查参与奖励，不自动参赛。");
        }
        if (view.Action == BudoAction.Match && view.Goal is { } goal &&
            !progress.CanStart(goal.Counter, goal.Value))
        {
            Leave($"上局后{goal.Counter}仍为 {goal.Value}/{goal.Target}，不重复匹配。");
            return;
        }
        if (view.Point is not { } point || !Open && view.Action is not (BudoAction.Back or BudoAction.Result or BudoAction.Dismiss))
            return;
        var down = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!screen.TapAt(point, touch, holdMs: 60, pressed: down)) return;
        receipt = down.Task;
        pressed = view;
        request = null;
        nextTap = now + Qpc.Milliseconds(700);
    }

    private BudoView? Observe(FrameStamp frame)
    {
        var result = ocr.TakeConfirmed(frame, item => item.Frame == request && item.Region == "budo");
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, Qpc.Now, 1000)) request = null;
        if (result?.Error is { } error) throw error;
        if (result is not null)
        {
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            var labels = BudoPage.Labels(result.Words);
            var back = reader.MatchOptional("family-war/list-back") ?? reader.MatchOptional("daily-cleanup/nav-quiz-back");
            // Match only event screens reached through the verified card. Reject stale OCR
            // as a whole, so a moving digit or an obscured cost cannot authorize a tap.
            if (!labels.All(w => OcrLabels.SameGlyphs(evidence, bgra, new(w.X, w.Y, w.Width, w.Height))))
                return default(BudoView);
            if (returning && back.HasValue && labels.Any(w => w.Y < 180 &&
                (w.Text.Contains("武道大会", StringComparison.Ordinal) || w.Text == "赛事")))
                return new(BudoAction.Back, back);
            var view = BudoPage.Read(labels, Window, queued, fought, relayed, need, back);
            if (returning && view.Action != BudoAction.Result) return default(BudoView);
            if (view.Action is BudoAction.Match or BudoAction.Claim or BudoAction.Ready or BudoAction.Accept or BudoAction.Relay &&
                view.Point is { } target && !Enabled(target)) return default(BudoView);
            return view;
        }
        if (request is null)
        {
            Cv2.CvtColor(rgba, evidence, ColorConversionCodes.RGBA2BGRA);
            ocr.Submit(frame, "budo", evidence, new Rect(70, 5, 1185, 700));
            request = frame;
        }
        return null;
    }

    private bool Enabled(ScreenPoint point) =>
        WeekendVision.Share(rgba, new(point.X - 46, point.Y - 17, 92, 34), static p =>
            p.Item0 > 200 && p.Item1 > 140 && p.Item0 - p.Item2 > 65 ||
            p.Item1 > 145 && (p.Item1 - p.Item0 > 54 || p.Item2 - p.Item0 > 64), step: 2) > .32;

    private bool CheckPress()
    {
        if (receipt is null) return true;
        if (!receipt.IsCompleted) return false;
        bool sent = receipt.IsCompletedSuccessfully && receipt.Result;
        receipt = null;
        if (!sent) { pressed = previous = default; return false; }
        changed = Qpc.Now;
        switch (pressed.Action)
        {
            case BudoAction.Duel:
                entered = true;
                break;
            case BudoAction.Back when pressed.Goal is { } goal:
                need = goal;
                break;
            case BudoAction.Claim:
                claiming = true;
                need = null;
                break;
            case BudoAction.Dismiss:
                claiming = false;
                break;
            case BudoAction.Match when pressed.Goal is { } goal:
                progress.Started(goal.Counter, goal.Value);
                status($"武道大会 · {Window.Group}组参与{goal.Counter} {goal.Value}/{goal.Target}，已按下匹配。");
                queued = true;
                claiming = fought = relayed = false;
                need = null;
                hud.Reset();
                break;
            case BudoAction.Relay:
                relayed = true;
                break;
            case BudoAction.Result:
                queued = false;
                need = null;
                status("武道大会 · 已看到本局结算，复查参与奖励。");
                break;
        }
        return true;
    }

    private void Leave(string reason)
    {
        deferred = reason;
        returning = true;
        status($"武道大会 · {Window.Group}组{reason}");
    }

    public void Dispose()
    {
        reader.Dispose();
        combat.Dispose();
        hud.Dispose();
        rgba.Dispose();
        bgra.Dispose();
        evidence.Dispose();
    }
}
