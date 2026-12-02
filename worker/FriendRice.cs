using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FriendRice(string assets, OcrQueue ocr, DailyProgress progress, DateOnly day) :
    IActivity
{
    public static IActivity Create(string assets, OcrQueue ocr, DailyProgress progress, DateOnly day) =>
        new FriendRice(assets, ocr, progress, day);

    private readonly record struct Gift(ScreenPoint Point, int Count);

    private static readonly Rect Counter = new(875, 32, 194, 34);
    private static readonly Rect Empty = new(473, 302, 356, 87);
    private static readonly Rect FriendNames = new(292, 190, 232, 497);
    private readonly GameScreenReader reader = new(assets, friends: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat inboxEvidence = new();
    private readonly Mat scrollFrom = new();
    private readonly Mat difference = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private int remaining = progress.RemainingRiceGifts(day);
    private Task<bool>? reservation;
    private Gift pendingGift;
    private long giftGeneration;
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene lastScene;
    private long generation;
    private long sceneSince;
    private long nextAction;
    private bool inboxComplete;
    private bool inboxRead;
    private FrameStamp? request;

    public Task Completion => completion.Task;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) =>
        screen = reader.ReadMuMu(stamp, pixels, rgba);

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        long now = Qpc.Now;
        if (generation != stamp.Generation)
        {
            generation = stamp.Generation;
            request = null;
            inboxRead = false;
            sceneSince = now;
        }
        if (lastScene != screen.Scene)
        {
            lastScene = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneSince > Qpc.Milliseconds(90_000))
        {
            completion.TrySetException(new InvalidOperationException("未确认好友饭团收取或赠送状态。"));
            return;
        }
        if (now < nextAction)
            return;
        if (reservation is { } reserved)
        {
            if (!reserved.IsCompleted)
                return;
            reservation = null;
            if (!reserved.GetAwaiter().GetResult())
            {
                remaining = 0;
                return;
            }
            remaining -= pendingGift.Count;
            // A canceled or moved gift spends its reservation conservatively.
            if (giftGeneration == stamp.Generation &&
                FindGift(remaining + pendingGift.Count) is { } freshGift && freshGift == pendingGift &&
                screen.TapAt(freshGift.Point, touch, holdMs: 70))
            {
                inboxRead = false;
                Defer(now);
            }
            return;
        }
        switch (screen.Scene)
        {
            case GameScene.Home:
                if (screen.Tap(GameControl.OpenFriends, touch, holdMs: 70))
                    Defer(now);
                return;
            case GameScene.RiceInbox:
                ReadInbox(stamp, touch, now);
                return;
            case GameScene.Friends when !inboxComplete:
                if (screen.Tap(GameControl.OpenRiceInbox, touch, holdMs: 70))
                    Defer(now);
                return;
            case GameScene.Friends:
                CheckFriendList(stamp, touch, now);
                return;
            case GameScene.Reward:
                if (screen.Tap(GameControl.ConfirmResult, touch, holdMs: 70))
                    Defer(now);
                return;
            case GameScene.Guide:
                if (screen.Tap(GameControl.Entry, touch, holdMs: 70))
                    Defer(now);
                return;
            default:
                if (screen.Tap(GameControl.Back, touch, holdMs: 70))
                    Defer(now);
                return;
        }
    }

    private void ReadInbox(FrameStamp stamp, TouchLoop touch, long now)
    {
        var rows = ReceiptRows();
        if (!inboxRead)
        {
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            var result = ocr.TakeConfirmed(stamp, item => request == item.Frame);
            if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 800))
                request = null;
            if (result?.Error is { } error)
            {
                completion.TrySetException(error);
                return;
            }
            if (result is { } checkedText)
            {
                var cap = OcrLabels.Find(checkedText.Words, @"(?<![0-9])15/15(?![0-9])", Counter);
                var noReceipts = OcrLabels.Find(checkedText.Words, "暂无可收取的饭团", Empty);
                if (cap.Any(hit => OcrLabels.SameGlyphs(inboxEvidence, bgra, hit.Bounds)) ||
                    rows.Count == 0 && noReceipts.Any(hit => OcrLabels.SameGlyphs(inboxEvidence, bgra, hit.Bounds)))
                {
                    inboxComplete = true;
                }
                else
                {
                    inboxRead = rows.Count != 0 && RegionsMatch(inboxEvidence, bgra, Counter, 8);
                }
            }
            if (!inboxComplete && !inboxRead && request is null)
            {
                bgra.CopyTo(inboxEvidence);
                ocr.Submit(stamp, "friend-rice-inbox", bgra);
                request = stamp;
            }
        }
        if (inboxComplete)
        {
            if (screen.Tap(GameControl.Back, touch, holdMs: 70))
                Defer(now);
            return;
        }
        if (!inboxRead || rows.Count == 0)
            return;
        if (FindGift(remaining, rows) is { } gift)
        {
            Reserve(stamp, gift);
            return;
        }
        if (Enabled("friend-rice-collect", new(810, 625, 202, 55)) is not null &&
            screen.TapAt(new(908, 650), touch, holdMs: 70))
        {
            inboxRead = false;
            Defer(now);
        }
    }

    private void CheckFriendList(FrameStamp stamp, TouchLoop touch, long now)
    {
        if (remaining == 0)
        {
            completion.TrySetResult();
            return;
        }
        if (FindGift(remaining) is { } gift)
        {
            Reserve(stamp, gift);
            return;
        }
        using var names = new Mat(rgba, FriendNames);
        if (!scrollFrom.Empty())
        {
            Cv2.Absdiff(scrollFrom, names, difference);
            var mean = Cv2.Mean(difference);
            if ((mean.Val0 + mean.Val1 + mean.Val2) / 3 < 2)
            {
                completion.TrySetResult();
                return;
            }
        }
        if (touch.Swipe(stamp, new(855, 651), new(855, 282)))
        {
            names.CopyTo(scrollFrom);
            Defer(now);
        }
    }

    private void Reserve(FrameStamp stamp, Gift gift)
    {
        pendingGift = gift;
        giftGeneration = stamp.Generation;
        reservation = Task.Run(() => progress.ReserveRiceGifts(day, gift.Count));
    }

    private Gift? FindGift(int available, List<ScreenPoint?>? receipts = null)
    {
        if (available == 0)
            return null;
        if (screen.Is(GameScene.RiceInbox))
        {
            receipts ??= ReceiptRows();
            if (receipts.Count > 0 && receipts.Count <= available && BlankBelow(receipts.Count) &&
                Enabled("friend-rice-return", new(326, 625, 205, 54)) is not null)
                return new(new(425, 650), receipts.Count);
            foreach (ScreenPoint? reply in receipts)
                if (reply is { } point)
                    return new(point, 1);
        }
        if (screen.Is(GameScene.Friends) && inboxComplete)
        {
            for (int y = 183; y < 630; y += 42)
                if (Enabled("friend-row-gift", new(1155, y, 98, Math.Min(150, 697 - y))) is { } point)
                    return new(point, 1);
        }
        return null;
    }

    private List<ScreenPoint?> ReceiptRows()
    {
        List<ScreenPoint?> rows = [];
        for (int y = 82; y < 548; y += 93)
            if (reader.Match("daily-cleanup/friend-rice-claim", new(1039, y, 75, 89)) is not null)
                rows.Add(Enabled("friend-rice-envelope", new(922, y, 98, 89)));
        return rows;
    }

    private unsafe ScreenPoint? Enabled(string name, Rect zone)
    {
        int orange = 0;
        for (int y = zone.Y; y < zone.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y);
            for (int x = zone.X; x < zone.Right; x++)
            {
                Vec4b p = row[x];
                if (p.Item0 > 190 && p.Item1 > 65 && p.Item1 < p.Item0 - 25 && p.Item2 < 100)
                    orange++;
            }
        }
        return orange >= zone.Width * zone.Height * .035 ? reader.Match("daily-cleanup/" + name, zone) : null;
    }

    private unsafe bool BlankBelow(int count)
    {
        int start = 91 + 93 * count;
        if (start > 560)
            return false;
        int background = 0;
        for (int y = start + 5; y < 599; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y);
            for (int x = 196; x < 1113; x++)
            {
                Vec4b p = row[x];
                int min = Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
                int max = Math.Max(p.Item0, Math.Max(p.Item1, p.Item2));
                if (min >= 190 && max - min < 68)
                    background++;
            }
        }
        return background > (599 - start - 5) * (1113 - 196) * .997;
    }

    private bool RegionsMatch(Mat before, Mat current, Rect box, double tolerance)
    {
        using var oldRegion = new Mat(before, box);
        using var newRegion = new Mat(current, box);
        Cv2.Absdiff(oldRegion, newRegion, difference);
        var mean = Cv2.Mean(difference);
        return (mean.Val0 + mean.Val1 + mean.Val2) / 3 < tolerance;
    }

    private void Defer(long now)
    {
        nextAction = now + Qpc.Milliseconds(650);
        sceneSince = now;
    }

    public void Dispose()
    {
        try { reservation?.GetAwaiter().GetResult(); }
        finally
        {
            difference.Dispose();
            scrollFrom.Dispose();
            inboxEvidence.Dispose();
            bgra.Dispose();
            rgba.Dispose();
            reader.Dispose();
        }
    }
}
