using OpenCvSharp;

namespace Ninja3Worker;

// The global modal layer owns the calendar. A receipt belongs to the open
// banner only. Two character rotations can run on the same game day.
internal sealed class LimitedSignIn(string assets, Func<bool> takeReceipt) : IActivity
{
    public static IActivity Create(string assets, Func<bool> confirmed) => new LimitedSignIn(assets, confirmed);

    private readonly GameScreenReader reader = new(assets, limited: true);
    private readonly Mat upright = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    private readonly record struct Tabs(int Selected, int Visible);
    private Tabs tabs, previousTabs;
    private GameScene previous;
    private int seen, visited, awaiting, switching;
    private long deadline, nextAction, stableSince, sequence;
    private bool received, returning, uncertain;
    private Task<bool>? down;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, upright);
        screen = reader.ReadUpright(stamp, upright, out var gray);
        tabs = screen.Is(GameScene.Summon) && gray is not null ? ReadTabs(upright, gray) : default;
    }

    private static Tabs ReadTabs(Mat rgba, Mat gray)
    {
        // The active tab has a long, sloping gold left edge. Use its own
        // 概率UP lettering as a same-frame template for the dimmed rows.
        int active = -1;
        for (int i = 0; i < 4; i++)
        {
            int rail = 0;
            for (int dy = -25; dy <= 25; dy += 2)
            {
                int x = 54 + i * 7 + dy / 13;
                for (int dx = -5; dx <= 5; dx++)
                {
                    var p = rgba.At<Vec4b>(150 + 106 * i + dy, x + dx);
                    if (p.Item0 < 220 || p.Item1 < 160 || p.Item0 - p.Item2 <= 64) continue;
                    rail++;
                    break;
                }
            }
            if (rail < 22) continue;
            if (active >= 0) return default;
            active = i;
        }
        if (active < 0) return default;
        var badge = new Rect(178 + active * 7, 166 + active * 106, 65, 19);
        int yellow = 0, ink = 0;
        for (int y = badge.Y; y < badge.Bottom; y += 2)
        for (int x = badge.X; x < badge.Right; x += 2)
        {
            var p = rgba.At<Vec4b>(y, x);
            if (p.Item0 > 170 && p.Item1 > 120 && p.Item0 - p.Item2 > 85) yellow++;
            if (Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) < 50) ink++;
        }
        if (yellow < 55 || ink < 45) return default;
        using var label = new Mat(gray, badge);
        using var scores = new Mat();
        int visible = 1 << active;
        for (int i = 0; i < 4; i++)
        {
            if (i == active) continue;
            using var other = new Mat(gray, new Rect(130 + 7 * i, 153 + 106 * i, 121, 46));
            Cv2.MatchTemplate(other, label, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double score);
            if (score >= .88) visible |= 1 << i;
        }
        return new(1 << active, visible);
    }

    // 祈愿武器 and 魂匣商店 remain adjacent with or without the optional
    // exchange shop on the left and timed key offer on the right.
    private static bool WeaponFooter(Mat image)
    {
        static bool White(Vec4b p) => WeekendVision.Minimum(p) > 190;
        static bool Gold(Vec4b p) => p.Item0 > 163 && p.Item1 > 103 && p.Item0 - p.Item2 > 96;
        return Pair(168, 267) || Pair(267, 367);

        bool Pair(int shrine, int shop) =>
            WeekendVision.Share(image, new(shrine - 38, 663, 76, 23), White, step: 2) > .12 &&
            WeekendVision.Share(image, new(shop - 38, 663, 76, 23), White, step: 2) > .15 &&
            WeekendVision.Share(image, new(shrine - 24, 643, 48, 20), Gold, step: 2) > .32 &&
            WeekendVision.Share(image, new(shop - 24, 643, 48, 20), White, step: 2) > .32;
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted || stamp.Sequence <= sequence || !touch.IsCurrent(stamp)) return;
        sequence = stamp.Sequence;
        long now = Qpc.Now;
        if (deadline == 0) deadline = now + Qpc.Milliseconds(75_000);
        if (now >= deadline)
        {
            completion.TrySetException(new ActivityDeferredTodayException("未确认限时签到入口或领取状态，保留未完成进度"));
            return;
        }
        if (down is not null)
        {
            if (!down.IsCompleted) return;
            if (!down.IsCompletedSuccessfully || !down.Result)
            {
                awaiting = switching = 0;
                returning = false;
                nextAction = 0;
            }
            down = null;
        }
        if (takeReceipt() && awaiting != 0)
        {
            visited |= awaiting;
            received = true;
            awaiting = 0;
        }
        if (previous != screen.Scene || tabs.Selected != previousTabs.Selected)
        {
            previous = screen.Scene;
            previousTabs = tabs;
            stableSince = now;
            touch.ChangeScene(stamp);
            return;
        }
        if (now < nextAction || awaiting != 0) return;
        if (screen.Is(GameScene.Home))
        {
            if (returning || received && (seen & ~visited) == 0)
            {
                if (received && !uncertain) completion.TrySetResult();
                else completion.TrySetException(new ActivityDeferredTodayException("当前没有可确认的十日签到入口"));
            }
            else if (screen.Entry is { } entry) Press(entry);
            return;
        }
        if (!screen.Is(GameScene.Summon) || returning) return;
        if (switching != 0 && tabs.Selected != switching) return;
        switching = 0;
        if (tabs.Selected != 0)
        {
            seen |= tabs.Visible | previousTabs.Visible;
            if ((visited & tabs.Selected) == 0)
            {
                if (screen.LimitedSignIn is { } footer)
                {
                    if (Press(footer)) awaiting = tabs.Selected;
                    return;
                }
                // Weapon banners also carry UP. Wait for the footer animation.
                if (now - stableSince < Qpc.Milliseconds(2500)) return;
                if (!WeaponFooter(upright)) uncertain = true;
                visited |= tabs.Selected;
            }
            int other = tabs.Visible & ~visited;
            if (other != 0)
            {
                int row = System.Numerics.BitOperations.TrailingZeroCount((uint)other);
                if (Press(new(111, 150 + row * 106))) switching = 1 << row;
                return;
            }
            if ((seen & ~visited) != 0) return;
        }
        else if (now - stableSince < Qpc.Milliseconds(3500) || seen != 0) return;
        if (screen.Back is { } back && Press(back)) returning = true;

        bool Press(ScreenPoint target)
        {
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!screen.TapAt(target, touch, holdMs: 70, pressed: receipt)) return false;
            down = receipt.Task;
            nextAction = now + Qpc.Milliseconds(1300);
            return true;
        }
    }

    public void Dispose()
    {
        upright.Dispose();
        reader.Dispose();
    }
}
