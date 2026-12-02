using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class MailboxRewards(string assets) : IActivityStatus
{
    public static IActivityStatus Create(string assets) =>
        new MailboxRewards(assets);

    private readonly GameScreenReader navigation = new(assets, navigation: true, freeAttempts: true, mailbox: true);
    private readonly Mat rgba = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long started, nextTap, generation, bulkAt;
    private int bulkAttempts;
    private bool pending, bulkPending, bulkChecked, gotRewards, returning;
    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
    public string CompletionStatus => gotRewards ? "邮件奖励已领取。" : "邮件已检查，没有可领取的附件。";

    internal static readonly ScreenPoint Close = new(1168, 93);
    internal static bool Visible(Mat rgba) =>
        rgba.At<Vec4b>(115, 525) is { Item0: < 31, Item1: < 38, Item2: < 57 } &&
        rgba.At<Vec4b>(292, 406) is { Item0: < 41, Item1: < 49, Item2: < 67 } &&
        rgba.At<Vec4b>(650, 1172) is { Item0: > 70 and < 115, Item1: > 88 and < 130, Item2: > 120 and < 162 } &&
        WeekendVision.Share(rgba, new(1151, 74, 37, 36), static p => WeekendVision.Minimum(p) > 210) > .19;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels) => GameScreenReader.CopyUpright(pixels, rgba);

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        long now = Qpc.Now;
        if (generation != frame.Generation) { generation = frame.Generation; started = now; nextTap = 0; }
        if (now < nextTap || Completion.IsCompleted) return;
        if (now - started > Qpc.Milliseconds(30_000))
            throw new TimeoutException("未确认邮件附件状态，稍后重试。");
        bool home = navigation.ReadLoginHome(rgba, allowDailyVariant: true);
        bool mailbox = Visible(rgba);
        if (pending && Match("payout") is not null && Match("confirm") is { } ok &&
            FamilyWarScreen.Yellow(rgba, ok.X + 75, ok.Y) && Tap(ok))
        {
            ConfirmPayout();
            return;
        }
        if (mailbox && Match("title") is not null)
        {
            if (bulkChecked || Match("empty") is not null || bulkPending && Match("no-attachment") is not null)
            {
                if (Tap(Close)) returning = true;
                return;
            }
            if (bulkPending && now - bulkAt <= Qpc.Milliseconds(2700)) return;
            if (pending && !bulkPending && Match("claimed") is not null) ConfirmPayout();
            if (!pending && Match("claim") is { } claim &&
                WeekendVision.Share(rgba, new(claim.X - 56, claim.Y - 17, 112, 34), BattlePassPage.IsGold, step: 2) > .25 && Tap(claim))
            {
                pending = true;
                return;
            }
            if (bulkAttempts < 3 && Match("bulk") is { } all && Tap(new(324, all.Y), 220))
            {
                BeginBulk();
                return;
            }
        }
        if (home && !mailbox && (!pending || returning))
            AtHome();

        ScreenPoint? Match(string name) => navigation.Match("daily-cleanup/mail-" + name);

        bool AtHome() => returning ? completion.TrySetResult() :
            Tap(new GameScreen(frame, GameScene.Home).Find(GameControl.OpenMail));

        void ConfirmPayout()
        {
            gotRewards = true;
            bulkChecked |= bulkPending;
            pending = bulkPending = false;
        }

        void BeginBulk()
        {
            bulkPending = pending = true;
            bulkAt = now;
            bulkAttempts++;
        }

        bool Tap(ScreenPoint? target, int wait = 580)
        {
            if (target is not { } point || !new GameScreen(frame, GameScene.Unknown).TapAt(point, touch, holdMs: 65)) return false;
            nextTap = now + Qpc.Milliseconds(wait);
            return true;
        }
    }

    public void Dispose()
    {
        navigation.Dispose();
        rgba.Dispose();
    }
}
