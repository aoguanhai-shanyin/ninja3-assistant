using System.Text;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class FreeDailyAttempt(string assets, OcrQueue ocr, FreeDailyKind kind) : IActivity
{
    public static IActivity Create(string assets, OcrQueue ocr, FreeDailyKind kind) =>
        new FreeDailyAttempt(assets, ocr, kind);

    private readonly GameScreenReader reader = new(assets, freeAttempts: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat previousText = new();
    private readonly Mat difference = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly GameScene target = kind switch
    {
        FreeDailyKind.Blessing => GameScene.FamilyPrayer,
        FreeDailyKind.Weapon => GameScene.SilverVault,
        _ => GameScene.CurseRefinement
    };
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene previousScene;
    private FrameStamp? request;
    private Rect textArea;
    private long generation;
    private long sceneSince;
    private long nextAction;
    private int scrolls;
    private bool submitted;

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
            sceneSince = now;
        }
        if (previousScene != screen.Scene)
        {
            previousScene = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneSince > Qpc.Milliseconds(30_000))
        {
            completion.TrySetException(new InvalidOperationException("无法确认免费任务的当前页面或结果。"));
            return;
        }
        if (now < nextAction)
            return;
        if (screen.Is(target) && screen.FreeAttempt is not null)
        {
            if (!submitted && screen.Tap(GameControl.FreeAttempt, touch, holdMs: 70))
            {
                submitted = true;
                Defer(now);
            }
            else if (submitted && kind == FreeDailyKind.Blessing)
                ReadAvailability(stamp, now);
            return;
        }
        if (screen.Is(GameScene.Reward) && screen.Tap(GameControl.ConfirmResult, touch, holdMs: 70))
        {
            Defer(now);
            return;
        }
        if (Navigate(touch))
        {
            Defer(now);
            return;
        }
        if (screen.Is(target))
            ReadAvailability(stamp, now);
    }

    private bool Navigate(TouchLoop touch)
    {
        switch (screen.Scene)
        {
            case GameScene.Guide:
                return screen.Tap(GameControl.Entry, touch, holdMs: 70);
            case GameScene.Home when kind == FreeDailyKind.Blessing && screen.Entry is not null:
                return screen.Tap(GameControl.OpenFamilyHall, touch, holdMs: 70);
            case GameScene.Home:
                return screen.Tap(GameControl.Entry, touch, holdMs: 70);
            case GameScene.FamilyHall when kind == FreeDailyKind.Blessing:
                return screen.Tap(GameControl.Entry, touch, holdMs: 70);
            case GameScene.GoldVault when kind == FreeDailyKind.Curse:
                return screen.Tap(GameControl.Entry, touch, holdMs: 70);
            case GameScene.Summon or GameScene.SilverVault when kind == FreeDailyKind.Curse:
            case GameScene.Summon or GameScene.GoldVault when kind == FreeDailyKind.Weapon:
                var vault = kind == FreeDailyKind.Curse ? reader.FindGoldVaultCard() : reader.FindSilverVaultCard();
                if (vault is { } card)
                    return screen.TapAt(card, touch, holdMs: 70);
                if (scrolls < 3 && touch.Swipe(screen.Frame, new(150, 545), new(150, 325)))
                {
                    scrolls++;
                    return true;
                }
                return false;
            default:
                return !screen.Is(target) && screen.Tap(GameControl.Back, touch, holdMs: 70);
        }
    }

    private void ReadAvailability(FrameStamp stamp, long now)
    {
        Rect area = kind switch
        {
            FreeDailyKind.Weapon => new(620, 570, 330, 140),
            FreeDailyKind.Curse => new(280, 575, 320, 135),
            _ when submitted && screen.FreeAttempt is not null => new(300, 235, 660, 47),
            _ => new(65, 580, 465, 60)
        };
        using var current = new Mat(rgba, area);
        Cv2.CvtColor(current, bgra, ColorConversionCodes.RGBA2BGRA);
        OcrQueue.Result? result = ocr.TakeConfirmed(stamp, item =>
        {
            if (request != item.Frame || textArea != area)
                return false;
            Cv2.Absdiff(previousText, bgra, difference);
            var error = Cv2.Mean(difference);
            return (error.Val0 + error.Val1 + error.Val2) / 3 < 12;
        });
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 750))
            request = null;
        if (result?.Error is { } failure)
        {
            completion.TrySetException(failure);
            return;
        }
        if (result is { } checkedText)
        {
            string text = string.Concat((checkedText.Text ?? "").Normalize(NormalizationForm.FormKC)
                .Where(c => !char.IsWhiteSpace(c)));
            if (kind == FreeDailyKind.Blessing && submitted && text.Contains("服务器维护期间", StringComparison.Ordinal))
            {
                completion.TrySetException(new InvalidOperationException("家族祈福处于维护，保留今日次数待重试。"));
                return;
            }
            if (IsCompleted(kind, text))
            {
                completion.TrySetResult();
                return;
            }
        }
        if (request is null)
        {
            textArea = area;
            bgra.CopyTo(previousText);
            ocr.Submit(stamp, "daily-attempt", bgra);
            request = stamp;
        }
    }

    internal static bool IsCompleted(FreeDailyKind kind, string text) => kind == FreeDailyKind.Blessing
        ? PrayerCount().IsMatch(text)
        : kind == FreeDailyKind.Weapon && PaidSingleDrawAfterCooldown().IsMatch(text) ||
            (text.Contains("免费", StringComparison.Ordinal) ||
            kind == FreeDailyKind.Weapon && text.Contains("下次晚费:", StringComparison.Ordinal)) &&
            Cooldown().IsMatch(text);

    private void Defer(long now) => nextAction = now + Qpc.Milliseconds(650);

    [GeneratedRegex("[祈析]福?[次坎]数:[1-5]/5")]
    private static partial Regex PrayerCount();

    [GeneratedRegex("小时|分钟|[0-9]+分")]
    private static partial Regex Cooldown();

    [GeneratedRegex(@"[0-9]{1,2}(?:小时(?:[0-9]{1,2}分)?|分钟?)[\p{P}\s]*[0-9]+/1召唤一次")]
    private static partial Regex PaidSingleDrawAfterCooldown();

    public void Dispose()
    {
        difference.Dispose();
        previousText.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
