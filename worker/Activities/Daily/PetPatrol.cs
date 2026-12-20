using OpenCvSharp;
using System.Text.RegularExpressions;

namespace Ninja3Worker;

internal sealed class PetPatrol(string assets, OcrQueue ocr, string reward, int materialsLeft = PetPatrol.DailyLimit) : IPetActivity
{
    public static IPetActivity Create(string assets, OcrQueue ocr, string reward, int materialsLeft = PetPatrol.DailyLimit) =>
        new PetPatrol(assets, ocr, reward, materialsLeft);

    internal const int DailyLimit = 25;
    // Exclude the moving clock icon, which OCR sometimes reads as a leading digit.
    private static readonly Rect HomeCountdown = new(110, 298, 72, 21);
    private static readonly Rect PatrolCountdown = new(825, 625, 238, 92);
    private static readonly Rect Title = new(110, 15, 235, 75);
    private static readonly Rect MainAction = new(915, 625, 300, 91);
    private static readonly Rect RouteNames = new(0, 135, 135, 420);
    private static readonly Rect ExtraFood = new(1155, 130, 110, 405);
    private static readonly Rect StartButton = new(995, 610, 255, 80);
    private static readonly Rect RewardPreview = new(239, 595, 108, 109);
    private static readonly Rect FoodStock = new(1214, 25, 39, 32);
    // The home timer omits zero minutes, e.g. 01小时40秒 at 01:00:40.
    private const string Countdown = @"(?:(?<h>[0-9]{1,2})小时(?:(?<m>[0-9]{1,2})分钟?|(?<s>[0-9]{1,2})秒)?|" +
        @"(?<m>[0-9]{1,2})分钟?(?:(?<s>[0-9]{1,2})秒)?|(?<s>[0-9]{1,2})秒|" +
        @"(?<h>[0-9]{1,2}):(?<m>[0-9]{2}):(?<s>[0-9]{2}))";
    private const string FullCountdown = "^" + Countdown + "$";
    private readonly GameScreenReader reader = new(assets, freeAttempts: true, petPatrol: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat difference = new();
    private readonly Mat beforeScroll = new();
    private readonly Mat stockImage = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly string route = reward switch
    {
        "exp" => "雾之湖",
        "coins" => "忍村",
        "hammers" => "雷王山",
        _ => throw new ArgumentException("巡逻奖励须为经验、忍币或强化锤。", nameof(reward))
    };
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene previousScene;
    private FrameStamp? request;
    private long generation;
    private long startedAt;
    private long nextAction;
    private bool sentClaim;
    private bool startedPatrol;
    private bool retriedHomeTimer;
    private PendingPatrol? stockCheck;
    private PendingPatrol? submitted;

    private sealed record PendingPatrol(ScreenPoint Start, int Cost, int Hours, ScreenPoint ExtraFoodLabel, Rect CostLabel);

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
    public DateTimeOffset? RecheckAt { get; private set; }
    public int UsedMaterials { get; private set; }
    public string CompletionStatus { get; private set; } = "";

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
            stockCheck = null;
            startedAt = now;
        }
        if (previousScene != screen.Scene)
        {
            previousScene = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - startedAt > Qpc.Milliseconds(40_000))
        {
            Fail("未确认通灵兽巡逻状态。");
            return;
        }
        if (now < nextAction)
            return;
        if (reader.FindHomePetEntry(screen) is { } pet)
        {
            if (screen.TapAt(pet, touch, holdMs: 70))
                Defer(now);
            return;
        }
        if (screen.Is(GameScene.Reward) && screen.Tap(GameControl.ConfirmResult, touch, holdMs: 70) ||
            screen.Scene is not (GameScene.Home or GameScene.Unknown) && screen.Tap(GameControl.Back, touch, holdMs: 70))
        {
            Defer(now);
            return;
        }
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var confirmed = ocr.TakeConfirmed(stamp, item => request == item.Frame);
        if (confirmed is not null || request is { } sent && ocr.RequestExpired(sent, now, 850))
            request = null;
        if (confirmed?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (confirmed is { } result)
        {
            if (result.Region == "pet-food-stock")
            {
                var candidate = stockCheck;
                stockCheck = null;
                if (candidate is not null && StartWithStock(result.Words, candidate, touch, now))
                    return;
            }
            else if (Act(result.Words, touch, now))
                return;
        }
        if (request is null)
        {
            bgra.CopyTo(evidence);
            if (stockCheck is not null)
            {
                using var stock = new Mat(bgra, FoodStock);
                Cv2.CvtColor(stock, stockImage, ColorConversionCodes.BGRA2GRAY);
                Cv2.Threshold(stockImage, stockImage, 165, 255, ThresholdTypes.BinaryInv);
                Cv2.Resize(stockImage, stockImage, new(FoodStock.Width * 4, FoodStock.Height * 4), 0, 0, InterpolationFlags.Cubic);
                Cv2.CvtColor(stockImage, stockImage, ColorConversionCodes.GRAY2BGRA);
                ocr.Submit(stamp, "pet-food-stock", stockImage);
            }
            else if (screen.Is(GameScene.Home))
                ocr.Submit(stamp, "pet-home-countdown", bgra, HomeCountdown);
            else
                ocr.Submit(stamp, "pet-patrol", bgra);
            request = stamp;
        }
    }

    private bool Act(OcrQueue.Word[] words, TouchLoop touch, long now)
    {
        if (screen.Is(GameScene.Home))
        {
            var remaining = RemainingUpperBound(Label(words, FullCountdown, HomeCountdown)?.Text);
            if (remaining is null && !HomeTimer(rgba))
                return false;
            // A second can tick between OCR submission and the glyph check.
            if (remaining is null && !retriedHomeTimer)
            {
                retriedHomeTimer = true;
                return false;
            }
            return ConfirmPatrol(remaining);
        }

        if (Label(words, "通灵兽巡逻", Title) is not { } routeTitle)
        {
            if (Label(words, "今日已获得", new(790, 15, 165, 55)) is null)
                return false;
            if (Label(words, "领取巡逻奖励", MainAction) is { } claim)
            {
                if (!sentClaim && Tap(claim.Center))
                    return sentClaim = true;
                return false;
            }
            var remaining = RemainingUpperBound(Label(words, Countdown, PatrolCountdown)?.Text);
            if (remaining is not null || PatrolTimer(rgba))
                return ConfirmPatrol(remaining);
            var patrol = OcrLabels.Find(words, ".+", MainAction);
            if (materialsLeft < 2 && patrol is [{ Text: "巡逻" } idle] && Fresh(idle))
                return Finish("通灵兽今日剩余用量不足一轮，05:00 后再检查。");
            return !startedPatrol && patrol is [{ Text: "巡逻" } button] && Fresh(button) && Tap(button.Center);
        }

        if (Label(words, "兵粮丸不足|兵粮丸不够", new(310, 220, 660, 355)) is not null)
        {
            if (Label(words, "确定", new(440, 430, 410, 190)) is { } confirm && !Tap(confirm.Center))
                return false;
            return Finish("特制兵粮丸不足，05:00 后再检查。");
        }
        if (startedPatrol)
            return false;
        var extra = Label(words, "[额額]外食物", ExtraFood);
        var selected = Label(words, route, RouteNames);
        // The game can reopen the selected lake with its first character under the floating chest.
        if (selected is null && reward == "exp" && extra is { } food)
        {
            int y = food.Center.Y;
            if (reader.HasPetExperienceReward())
                selected = Label(words, "之?湖", new(30, y + 12, 106, 65));
        }
        if (selected is not { } row)
        {
            // Inertial scrolling can move a visible route between the OCR frame and this one.
            // Only search further once the route names are stationary.
            if (!OcrLabels.SameGlyphs(evidence, bgra, RouteNames))
                return false;
            using var names = new Mat(bgra, RouteNames);
            if (!beforeScroll.Empty() && OcrLabels.SameGlyphs(beforeScroll, names, new(0, 0, names.Width, names.Height)))
                return Fail($"未找到巡逻路线{route}。");
            bool down = reward == "coins";
            if (touch.Swipe(screen.Frame, new(620, down ? 225 : 530), new(620, down ? 530 : 230)))
            {
                names.CopyTo(beforeScroll);
                Defer(now);
                return true;
            }
            return false;
        }
        int routeY = row.Center.Y;
        if (extra is null || routeY - extra.Value.Center.Y is < 12 or > 72)
        {
            if (Label(words, "未解锁|解锁后", new(0, routeY - 35, 1250, 110)) is not null)
                return Fail($"巡逻路线{route}尚未解锁。");
            return Tap(new(620, routeY + 20));
        }
        if (Label(words, "开始巡逻", StartButton) is not { } start || !EmptyFoodSlot(rgba, extra.Value.Center) ||
            !Fresh(routeTitle) || !PreviewUnchanged())
            return false;
        var duration = Label(words, "[248]小时", new(470, routeY - 10, 110, 76));
        var cost = Label(words, "[xX×][248]", new(1066, routeY - 10, 65, 76));
        if (duration is not { } hours || cost is not { } fee)
            return false;
        stockCheck = new(start.Center, fee.Text[^1] - '0', hours.Text[0] - '0', extra.Value.Center, fee.Bounds);
        return false; // The next OCR request reads the focused stock before any touch.

        OcrLabels.Hit? Label(OcrQueue.Word[] all, string pattern, Rect area) =>
            OcrLabels.Find(all, pattern, area).FirstOrDefault(Fresh) is { Bounds.Width: > 0 } hit ? hit : null;

        bool Tap(ScreenPoint point)
        {
            if (!screen.TapAt(point, touch, holdMs: 70))
                return false;
            Defer(now);
            return true;
        }
    }

    private bool StartWithStock(OcrQueue.Word[] words, PendingPatrol patrol, TouchLoop touch, long now)
    {
        if (!OcrLabels.SameGlyphs(evidence, bgra, FoodStock) ||
            !OcrLabels.SameGlyphs(evidence, bgra, StartButton) ||
            !OcrLabels.SameGlyphs(evidence, bgra, patrol.CostLabel) ||
            !PreviewUnchanged() || !EmptyFoodSlot(rgba, patrol.ExtraFoodLabel))
            return false;
        string text = OcrLabels.Compact(string.Concat(words.Select(word => word.Text)));
        if (patrol.Cost > materialsLeft)
            return Finish($"通灵兽今日剩余用量不足路线所需的 {patrol.Cost} 个兵粮丸，05:00 后再检查。");
        // The regular start button is also checked by the game when the stock digits are unclear.
        if (text.Length is >= 1 and <= 2 && text.All(char.IsAsciiDigit) &&
            int.TryParse(text, out int stock) && stock < patrol.Cost)
            return Finish($"特制兵粮丸剩余 {stock} 个，路线需要 {patrol.Cost} 个，05:00 后再检查。");
        if (!screen.TapAt(patrol.Start, touch, holdMs: 70))
            return false;
        submitted = patrol;
        startedPatrol = true;
        Defer(now);
        return true;
    }

    internal static TimeSpan? Remaining(string? timer)
    {
        if (timer is null)
            return null;
        var match = Regex.Match(timer, FullCountdown);
        if (!match.Success)
            return null;
        int hours = Part("h"), minutes = Part("m"), seconds = Part("s");
        if (minutes > 59 || seconds > 59)
            return null;
        var remaining = new TimeSpan(hours, minutes, seconds);
        return remaining <= TimeSpan.FromHours(8) ? remaining : null;

        int Part(string name) => int.TryParse(match.Groups[name].Value, out int value) ? value : 0;
    }

    internal static TimeSpan? RemainingUpperBound(string? timer)
    {
        var upperBound = Remaining(timer) + TimeSpan.FromSeconds(DailyCountdown.HiddenSeconds(timer));
        return upperBound > TimeSpan.FromHours(8) ? TimeSpan.FromHours(8) : upperBound;
    }

    private bool ConfirmPatrol(TimeSpan? remaining)
    {
        var now = DateTimeOffset.UtcNow;
        if (submitted is { } patrol)
        {
            UsedMaterials = patrol.Cost;
            remaining ??= TimeSpan.FromHours(patrol.Hours);
        }
        RecheckAt = now + (remaining ?? TimeSpan.FromMinutes(3)) + TimeSpan.FromSeconds(8);
        return Finish(UsedMaterials > 0
            ? $"通灵兽已开始巡逻，消耗 {UsedMaterials} 个兵粮丸，预计 {RecheckAt.Value.ToLocalTime():HH:mm} 回来领奖。"
            : $"通灵兽正在巡逻，预计 {RecheckAt.Value.ToLocalTime():HH:mm} 复查。");
    }

    private bool Finish(string message)
    {
        CompletionStatus = message;
        return completion.TrySetResult();
    }

    private bool Fresh(OcrLabels.Hit hit) => OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds);

    private bool PreviewUnchanged()
    {
        using var old = new Mat(evidence, RewardPreview);
        using var fresh = new Mat(bgra, RewardPreview);
        Cv2.Absdiff(old, fresh, difference);
        var mean = Cv2.Mean(difference);
        return (mean.Val0 + mean.Val1 + mean.Val2) / 3 < 9;
    }

    internal static unsafe bool EmptyFoodSlot(Mat rgba, ScreenPoint label)
    {
        int top = label.Y + 27;
        const int width = 41, height = 73, left = 1186;
        if (top < 0 || top + height > FrameLoop.Height)
            return false;
        Span<int> columns = stackalloc int[width];
        Span<int> rows = stackalloc int[height];
        columns.Clear();
        rows.Clear();
        for (int y = 0; y < height; y++)
        {
            Vec4b* data = (Vec4b*)rgba.Ptr(top + y);
            for (int x = 0; x < width; x++)
            {
                Vec4b pixel = data[left + x];
                if (pixel.Item0 > 225 && pixel.Item1 > 225 && pixel.Item2 > 225)
                {
                    columns[x]++;
                    rows[y]++;
                }
            }
        }
        int bestRow = 0, bestColumn = 0;
        for (int y = 1; y < height; y++)
            if (rows[y] > rows[bestRow]) bestRow = y;
        for (int x = 1; x < width; x++)
            if (columns[x] > columns[bestColumn]) bestColumn = x;
        Vec4b center = ((Vec4b*)rgba.Ptr(top + bestRow))[left + bestColumn];
        return rows[bestRow] >= 33 && columns[bestColumn] >= 33 &&
            center.Item0 > 225 && center.Item1 > 225 && center.Item2 > 225;
    }

    private static bool HomeTimer(Mat image) =>
        MatchColor(image, new(97, 302, 11, 13), static (r, g, b) => b > 170 && g > 80 && b - r > 55) > .5 &&
        MatchColor(image, new(111, 301, 70, 17), static (r, g, b) => Math.Max(r, Math.Max(g, b)) < 35) > .5 &&
        MatchColor(image, new(111, 301, 70, 17), static (r, g, b) => Math.Min(r, Math.Min(g, b)) > 200) > .08;

    private static bool PatrolTimer(Mat image)
    {
        using var cancel = new Mat(image, new Rect(1220, 650, 25, 42));
        var color = Cv2.Mean(cancel);
        return color.Val1 > 140 && color.Val2 > 200 &&
            MatchColor(image, new(885, 647, 139, 59), static (r, g, b) => Math.Min(r, Math.Min(g, b)) > 220) > .05;
    }

    private static unsafe double MatchColor(Mat image, Rect zone, Func<int, int, int, bool> match)
    {
        int count = 0;
        for (int y = zone.Y; y < zone.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)image.Ptr(y);
            for (int x = zone.X; x < zone.Right; x++)
                if (match(row[x].Item0, row[x].Item1, row[x].Item2)) count++;
        }
        return count / (double)(zone.Width * zone.Height);
    }

    private void Defer(long now)
    {
        nextAction = now + Qpc.Milliseconds(650);
        startedAt = now;
    }

    private bool Fail(string message) => completion.TrySetException(new InvalidOperationException(message));

    public void Dispose()
    {
        stockImage.Dispose();
        beforeScroll.Dispose();
        difference.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
