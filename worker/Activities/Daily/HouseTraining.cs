using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class HouseTraining(string assets, OcrQueue ocr, DailyProgress? progress = null) : IHouseActivity
{
    public static IHouseActivity Create(string assets, OcrQueue ocr, DailyProgress progress) =>
        new HouseTraining(assets, ocr, progress);

    internal static readonly TimeSpan RetryInterval = TimeSpan.FromMinutes(15);
    private enum Step { OpenTraining, Start, Confirm }
    private (Step Action, Task<bool> Pressed)? dispatch;
    private DailyProgress.HouseProgress? saved = progress?.ReadHouseProgress();
    private bool startRequested;
    private int swipes;
    private DateTimeOffset retryAt;
    public string? RetryReason { get; private set; }

    private static readonly Rect Clock = new(250, 675, 160, 35);
    private static readonly Rect Prompt = new(385, 320, 500, 130);
    private readonly GameScreenReader reader = new(assets, house: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat clockEvidence = new();
    private readonly Mat clockDifference = new();
    private readonly Mat enlarged = new();
    private readonly Mat padded = new();
    private readonly TaskCompletionSource<DateTimeOffset> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene previousScene;
    private FrameStamp? request;
    private bool clockRequest;
    private long generation;
    private long sceneStart;
    private long nextAction;
    private bool collected;
    private bool continued;

    public Task<DateTimeOffset> Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) =>
        screen = reader.ReadMuMu(stamp, pixels, rgba);

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted || !touch.IsCurrent(stamp) || screen.Frame != stamp)
            return;
        if (dispatch is { } pending)
        {
            if (!pending.Pressed.IsCompleted) return;
            dispatch = null;
            if (pending.Pressed.IsCompletedSuccessfully && pending.Pressed.Result)
            {
                if (pending.Action == Step.OpenTraining) collected = true;
                else if (pending.Action == Step.Start) startRequested = true;
                else continued = true;
            }
        }
        long now = Qpc.Now;
        if (generation != stamp.Generation)
        {
            generation = stamp.Generation;
            sceneStart = now;
            request = null;
        }
        if (previousScene != screen.Scene)
        {
            previousScene = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneStart > Qpc.Milliseconds(30_000))
        {
            completion.TrySetException(new InvalidOperationException("未确认小屋修炼状态。"));
            return;
        }
        if (now < nextAction)
            return;
        if (screen.Is(GameScene.HouseRiceShortage))
        {
            // A restored session can first see the dimmed badge behind the purchase prompt.
            if (saved is null && reader.Match("daily-cleanup/house-complete", dimmed: true) is not null)
                RememberPortrait();
            WaitForRetry("饭团不足，已取消购买");
        }
        if (RetryReason is not null)
        {
            if (screen.Scene is GameScene.House or GameScene.Home)
                completion.TrySetResult(retryAt);
            else if (screen.Scene is GameScene.HouseRiceShortage or GameScene.HousePicker or GameScene.HouseTrainingFee &&
                screen.Tap(GameControl.Back, touch, holdMs: 70))
                Defer(now);
            return;
        }
        if (screen.Scene is GameScene.HousePicker or GameScene.HouseTrainingFee)
        {
            ResumeTraining(touch, now);
            return;
        }
        if (screen.Tap(GameControl.OpenHouse, touch, holdMs: 70) ||
            screen.Is(GameScene.Reward) && screen.Tap(GameControl.ConfirmResult, touch, holdMs: 70) ||
            screen.Scene is not (GameScene.House or GameScene.Unknown or GameScene.Home or GameScene.Reward) &&
            screen.Tap(GameControl.Back, touch, holdMs: 70))
        {
            Defer(now);
            return;
        }
        if (screen.Is(GameScene.House) && !collected &&
            (screen.ClaimTraining is not null || screen.Entry is not null))
        {
            // After the reward is claimed the idle badge can be a completely different ninja.
            if (screen.ClaimTraining is not null ? !RememberPortrait() : saved?.RetryAt is null)
            {
                WaitForRetry("未能核对原修炼角色");
                return;
            }
            Press(screen.ClaimTraining ?? screen.Entry, Step.OpenTraining, touch, now);
            return;
        }
        if (screen.Scene is not (GameScene.House or GameScene.Unknown))
            return;

        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(stamp, item =>
        {
            if (request != item.Frame)
                return false;
            if (!clockRequest)
                return true;
            using var currentClock = new Mat(bgra, Clock);
            Cv2.Absdiff(clockEvidence, currentClock, clockDifference);
            var delta = Cv2.Mean(clockDifference);
            return (delta.Val0 + delta.Val1 + delta.Val2) / 3 < 8;
        });
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 900))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is { } current)
        {
            if (clockRequest)
            {
                if (screen.Is(GameScene.House) && PositiveCountdown(current.Words) is { } seconds)
                {
                    // The direct "continue" prompt fixes the ninja. After choosing from the list or
                    // restoring a pending run, a countdown alone cannot prove who was trained.
                    if (saved is { RetryAt: not null } && (!continued || startRequested) &&
                        !HousePortrait.Same(saved.Portrait, HousePortrait.Capture(rgba)))
                    {
                        WaitForRetry("修炼中的角色与记录不符");
                        return;
                    }
                    completion.TrySetResult(DateTimeOffset.UtcNow.AddSeconds(seconds));
                    return;
                }
            }
            else if (TryHouseText(touch, now, current))
            {
                return;
            }
            clockRequest = !clockRequest;
        }
        if (request is null)
        {
            if (!screen.Is(GameScene.House))
                clockRequest = false;
            if (clockRequest)
            {
                using var clock = new Mat(bgra, Clock);
                clock.CopyTo(clockEvidence);
                Cv2.Resize(clock, enlarged, default, 4, 4);
                Cv2.CopyMakeBorder(enlarged, padded, 30, 30, 30, 30, BorderTypes.Constant);
                ocr.Submit(stamp, "house-clock", padded);
            }
            else
            {
                bgra.CopyTo(evidence);
                ocr.Submit(stamp, "house-text", bgra);
            }
            request = stamp;
        }
    }

    private bool RememberPortrait()
    {
        var portrait = HousePortrait.Capture(rgba);
        if (portrait is null) return false;
        bool same = saved is not null && HousePortrait.Same(saved.Portrait, portrait);
        if (saved?.RetryAt is not null) return same;
        saved = new(1, portrait, DateTimeOffset.UtcNow, same ? saved?.Character : null);
        progress?.RecordHouseProgress(saved);
        return true;
    }

    private bool Press(ScreenPoint? point, Step step, TouchLoop touch, long now)
    {
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (point is not { } target || !screen.TapAt(target, touch, holdMs: 70, pressed: receipt)) return false;
        dispatch = (step, receipt.Task);
        Defer(now);
        return true;
    }

    private void WaitForRetry(string message)
    {
        if (RetryReason is not null) return;
        retryAt = DateTimeOffset.UtcNow + RetryInterval;
        RetryReason = message;
        if (saved is null) return;
        saved = saved with { RetryAt = retryAt };
        progress?.RecordHouseProgress(saved);
        if (saved.Character is { Length: > 0 } name) RetryReason += $"，保留{name}";
    }

    private void ResumeTraining(TouchLoop touch, long now)
    {
        if (saved is not { RetryAt: not null })
        {
            WaitForRetry("没有可核对的原角色记录");
            return;
        }
        bool selected = HousePortrait.FindInPicker(rgba, saved.Portrait, selected: true) is not null;
        if (screen.Is(GameScene.HouseTrainingFee))
        {
            if (continued) return;
            if (!startRequested || !selected) WaitForRetry("未确认修炼角色，已取消");
            else Press(screen.ConfirmResult, Step.Confirm, touch, now);
            return;
        }
        if (startRequested || continued) return;
        if (selected)
        {
            Press(screen.Entry, Step.Start, touch, now);
            return;
        }
        if (HousePortrait.FindInPicker(rgba, saved.Portrait, selected: false) is { } point)
        {
            if (screen.TapAt(point, touch, holdMs: 70)) Defer(now);
            return;
        }
        if (swipes >= 10)
        {
            WaitForRetry("列表中未找到原修炼角色");
            return;
        }
        if (!touch.Swipe(screen.Frame, new(823, 635), new(380, 635), 480)) return;
        swipes++;
        nextAction = now + Qpc.Milliseconds(1350);
    }

    private bool TryHouseText(TouchLoop touch, long now, OcrQueue.Result result)
    {
        string text = OcrLabels.Compact(result.Text ?? "");
        var prompt = OcrLabels.Find(result.Words, "是否消耗[0-9]+饭团继续进行修炼", Prompt);
        if (prompt.Length != 0)
        {
            if (continued || startRequested || text.Contains("勾玉", StringComparison.Ordinal) || prompt.Length != 1 ||
                prompt[0].Text != "是否消耗5饭团继续进行修炼" ||
                !screen.Is(GameScene.House) && !collected && !text.Contains("小屋", StringComparison.Ordinal))
                return false;

            var amount = OcrLabels.Find(result.Words, @"(?<![0-9])5(?=饭团)", Prompt);
            var fee = OcrLabels.Find(result.Words, "饭团", Prompt);
            var training = OcrLabels.Find(result.Words, "继续进行修炼", Prompt);
            var button = OcrLabels.Find(result.Words, "确定", new(700, 475, 220, 100));
            if (amount.Length == 1 && fee.Length == 1 && training.Length == 1 && button.Length == 1 &&
                amount[0].Bounds != fee[0].Bounds && amount[0].Bounds != training[0].Bounds &&
                new[] { amount[0], fee[0], training[0], button[0] }.All(hit =>
                    OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds)) &&
                Press(button[0].Center, Step.Confirm, touch, now))
                return true;
            return false;
        }
        return false;
    }

    internal static int? PositiveCountdown(OcrQueue.Word[] words)
    {
        var number = words.FirstOrDefault(word => Digits().IsMatch(word.Text));
        if (number is null || number.X >= 270)
            return null;
        string text = ApproximateHours().Replace(OcrLabels.Compact(string.Concat(words.Select(word => word.Text)))
            .Replace('時', '时'), "小时");
        if (text.Contains('时') && !Hours().IsMatch(text))
            return null;
        long total = 0;
        foreach (Match item in TimeUnit().Matches(text))
        {
            if (!int.TryParse(item.Groups[1].Value, out int numeric))
                return null;
            int unit = item.Groups[2].Value switch { "小时" => 3600, "秒" => 1, _ => 60 };
            total += (long)unit * numeric;
        }
        const int maximum = 7 * 24 * 3600;
        return total is > 0 and <= maximum
            ? Math.Min(maximum, (int)total + DailyCountdown.HiddenSeconds(text)) : null;
    }

    private void Defer(long now) => nextAction = now + Qpc.Milliseconds(650);

    [GeneratedRegex("[0-9]")]
    private static partial Regex Digits();

    [GeneratedRegex("[小卜刁下][:;]?时")]
    private static partial Regex ApproximateHours();

    [GeneratedRegex(@"[0-9]+小时")]
    private static partial Regex Hours();

    [GeneratedRegex(@"([0-9]+)(小时|分钟|分|秒)")]
    private static partial Regex TimeUnit();

    public void Dispose()
    {
        padded.Dispose();
        enlarged.Dispose();
        clockDifference.Dispose();
        clockEvidence.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
