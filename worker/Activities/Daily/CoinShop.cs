using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class CoinShop(string assets, OcrQueue ocr, bool bounty) : IActivity
{
    public static IActivity Create(string assets, OcrQueue ocr, bool bounty) =>
        new CoinShop(assets, ocr, bounty);

    private sealed record Item(int X, int Y, string Expected);
    private readonly GameScreenReader reader = new(assets, shops: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat difference = new();
    private readonly Mat enlarged = new();
    private readonly Mat padded = new();
    private readonly Mat stockPixels = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly HashSet<string> boughtBounty = new(StringComparer.Ordinal);
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene previous;
    private FrameStamp? request;
    private Item? pending;
    private Item? stockProbe;
    private Item? cachedItem;
    private int? cachedStock;
    private bool readingStock;
    private bool bountyAtStart;
    private bool confirmedPurchase;
    private Task<bool>? itemPress;
    private long generation;
    private long startedAt;
    private long nextAction;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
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
            startedAt = now;
        }
        if (previous != screen.Scene)
        {
            previous = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - startedAt > Qpc.Milliseconds(40_000))
        {
            Fail("未确认忍币商品、库存或购买结果。");
            return;
        }
        if (now < nextAction)
            return;
        if (itemPress is { } sentPress)
        {
            if (!sentPress.IsCompleted)
                return;
            if (!sentPress.Result)
            {
                if (confirmedPurchase)
                    confirmedPurchase = false;
                else
                    pending = null;
            }
            itemPress = null;
        }
        if (screen.Is(GameScene.Guide) && screen.Entry is { } guide && Tap(guide) ||
            screen.Is(GameScene.Reward) && screen.ConfirmResult is { } confirm && Tap(confirm))
            return;
        if (screen.Is(GameScene.ShopPurchase))
        {
            if (confirmedPurchase) return;
            if (pending is null)
                Tap(screen.Back!.Value);
            else if (screen.BuyWithNinjaCoins is not { } buy)
                Fail("购买按钮未显示忍币，已保留该商品。");
            else if (Tap(buy, verifyPress: true))
                confirmedPurchase = true;
            return;
        }

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(stamp, item => request == item.Frame);
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 850))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is { } confirmed)
        {
            if (readingStock && stockProbe is { } slot)
            {
                Rect bounds = StockRegion(slot);
                if (Stable(bounds, 6))
                {
                    using var current = new Mat(bgra, bounds);
                    current.CopyTo(stockPixels);
                    cachedItem = slot;
                    cachedStock = Stock(confirmed.Text ?? "");
                }
                stockProbe = null;
            }
            else if (Act(confirmed.Words))
            {
                return;
            }
        }
        if (request is null)
        {
            bgra.CopyTo(evidence);
            readingStock = stockProbe is not null && screen.Is(GameScene.DailyShop);
            Mat input = bgra;
            if (readingStock)
            {
                using var compact = new Mat(bgra, StockRegion(stockProbe!));
                Cv2.Resize(compact, enlarged, default, 3, 3, InterpolationFlags.Cubic);
                Cv2.CopyMakeBorder(enlarged, padded, 30, 30, 40, 40, BorderTypes.Constant);
                input = padded;
            }
            else if (screen.Is(bounty ? GameScene.BountyShop : GameScene.DailyShop))
            {
                // Keep only decision text at its original coordinates; visuals are checked on evidence.
                padded.Create(bgra.Size(), bgra.Type());
                padded.SetTo(Scalar.Black);
                if (bounty)
                {
                    Keep(new(0, 130, FrameLoop.Width, 75));
                    Keep(new(0, 530, FrameLoop.Width, 55));
                }
                else
                    foreach (int y in new[] { 110, 380 })
                    foreach (int x in new[] { 20, 257, 495, 731 })
                        Keep(StockRegion(new(x, y, "coin")));
                input = padded;

                void Keep(Rect bounds)
                {
                    using var stock = new Mat(bgra, bounds);
                    using var target = new Mat(padded, bounds);
                    stock.CopyTo(target);
                }
            }
            ocr.Submit(stamp, "coin-shop", input);
            request = stamp;
        }

        bool Act(OcrQueue.Word[] words)
        {
            string all = RegionText(words, new(0, 0, 1280, 720));
            if (pending is not null && !confirmedPurchase)
                return false;
            if (screen.Scene is GameScene.BountyShop or GameScene.DailyShop)
            {
                if (confirmedPurchase)
                {
                    if (bounty && pending is { } purchased)
                        boughtBounty.Add(purchased.Expected);
                    pending = null;
                    confirmedPurchase = false;
                }
                else if (pending is not null)
                    return false;
            }
            switch (screen.Scene)
            {
                case GameScene.Home when screen.Find(GameControl.OpenShop) is { } shopEntrance:
                    var shop = OcrLabels.Find(words, "商.?店", new(180, 620, 590, 95)).FirstOrDefault(hit =>
                        OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds));
                    return Tap(shop.Bounds.Width > 0 ? shop.Center : shopEntrance);
                case GameScene.LimitedShop:
                case GameScene.Shop:
                case GameScene.DailyShop when bounty:
                case GameScene.BountyShop when !bounty:
                    return screen.Find(bounty ? GameControl.OpenBountyShop : GameControl.OpenDailyShop) is { } tab && Tap(tab);
                case GameScene.BountyShop:
                    if (!bountyAtStart)
                    {
                        if (touch.Swipe(stamp, new(250, 400), new(950, 400)))
                        {
                            nextAction = now + Qpc.Milliseconds(650);
                            return bountyAtStart = true;
                        }
                        return false;
                    }
                    foreach (string grade in new[] { "D", "C" })
                    {
                        if (boughtBounty.Contains(grade))
                            continue;
                        ScreenPoint? card = reader.FindBountyShopBookletTitle(grade);
                        if (card is not { } point)
                            continue;
                        int left = Math.Max(0, point.X - 120);
                        Rect panel = new(left, 130, Math.Min(1280, point.X + 120) - left, 505);
                        Match count = BountyStock().Match(RegionText(words, panel));
                        if (!count.Success || !int.TryParse(count.Groups[1].Value, out int available) || available <= 0 ||
                            !Stable(panel, 8))
                            continue;
                        int priceX = Math.Max(0, point.X - 70);
                        if (reader.HasNinjaCoin(new(priceX, 580, Math.Min(1280, point.X + 100) - priceX, 55)) &&
                            Tap(new(point.X, 360), verifyPress: true))
                        {
                            pending = new(point.X, 360, grade);
                            return true;
                        }
                        return false;
                    }
                    if (boughtBounty.Count == 2 || all.Contains("神龙之血", StringComparison.Ordinal) &&
                        all.Contains("本周", StringComparison.Ordinal) &&
                        reader.FindBountyShopBookletTitle("D") is null && reader.FindBountyShopBookletTitle("C") is null)
                        return completion.TrySetResult();
                    return false;
                case GameScene.DailyShop:
                    int empty = 0;
                    Item? unread = null;
                    foreach (int y in new[] { 110, 380 })
                    foreach (int x in new[] { 20, 257, 495, 731 })
                    {
                        if (!reader.HasNinjaCoin(new(x + 35, y + 200, 180, 50)))
                            continue;
                        Item item = new(x, y, "coin");
                        Rect stock = StockRegion(item);
                        if (!Stable(stock, 6))
                            continue;
                        int? left = Stock(RegionText(words, new(x, y, 230, 250))) ??
                            (RegionText(words, stock) == "剩余次数:0" ? 0 : null);
                        if (left is null && cachedItem == item)
                        {
                            using var current = new Mat(bgra, stock);
                            if (Similar(stockPixels, current, 6))
                                left = cachedStock;
                        }
                        if (left is > 0 && Tap(new(x + 115, y + 130), verifyPress: true))
                        {
                            pending = item;
                            return true;
                        }
                        if (left == 0)
                            empty++;
                        else
                            unread ??= item;
                    }
                    if (unread is not null)
                        stockProbe = unread;
                    else if (empty > 0)
                        return completion.TrySetResult();
                    return false;
                default:
                    return screen.Back is { } back && Tap(back);
            }
        }

        bool Tap(ScreenPoint point, bool verifyPress = false)
        {
            var pressed = verifyPress ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            if (!screen.TapAt(point, touch, holdMs: 70, pressed: pressed))
                return false;
            itemPress = pressed?.Task;
            nextAction = now + Qpc.Milliseconds(650);
            return true;
        }
    }

    private static string RegionText(OcrQueue.Word[] words, Rect area) =>
        OcrLabels.Compact(string.Concat(words.Where(word => area.Contains(new Point(word.Center.X, word.Center.Y)))
            .Select(word => word.Text)));

    internal static int? Stock(string text)
    {
        Match match = DailyStock().Match(OcrLabels.Compact(text));
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int left))
            return null;
        if (match.Groups[2].Length > 0 && (!int.TryParse(match.Groups[2].Value, out int total) ||
            total <= 0 || left > total))
            return null;
        return left;
    }

    private static Rect StockRegion(Item item) => new(item.X + 10, item.Y + 30, 210, 46);

    private bool Stable(Rect box, double tolerance)
    {
        using var before = new Mat(evidence, box);
        using var after = new Mat(bgra, box);
        return Similar(before, after, tolerance);
    }

    private bool Similar(Mat before, Mat after, double tolerance)
    {
        if (before.Empty() || before.Size() != after.Size())
            return false;
        Cv2.Absdiff(before, after, difference);
        var mean = Cv2.Mean(difference);
        return (mean.Val0 + mean.Val1 + mean.Val2) / 3 < tolerance;
    }

    private bool Fail(string reason) => completion.TrySetException(new InvalidOperationException(reason));

    [GeneratedRegex(@"(?:今日|日)剩余([0-9]+)")]
    private static partial Regex BountyStock();

    [GeneratedRegex(@"剩余次数:([0-9]+)/([0-9]*)")]
    private static partial Regex DailyStock();

    public void Dispose()
    {
        stockPixels.Dispose();
        padded.Dispose();
        enlarged.Dispose();
        difference.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
