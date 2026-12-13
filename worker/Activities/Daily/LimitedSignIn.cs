using OpenCvSharp;

namespace Ninja3Worker;

// The global modal layer owns the calendar and the reward popup. This activity
// only opens the campaign from its verified entrance and waits for confirmation.
internal sealed class LimitedSignIn(string assets, Func<bool> confirmed) : IActivity
{
    public static IActivity Create(string assets, Func<bool> confirmed) => new LimitedSignIn(assets, confirmed);

    private readonly GameScreenReader reader = new(assets, limited: true);
    private readonly Mat upright = new();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    private GameScene previous;
    private long deadline;
    private long nextAction;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        screen = reader.ReadMuMu(stamp, pixels, upright);
        if (screen.Is(GameScene.Summon) && screen.Find(GameControl.LimitedSignIn) is null)
        {
            // The game packs the footer left when an optional shortcut is absent.
            // Match the same campaign button only in the other valid footer slot.
            screen = screen with
            {
                LimitedSignIn = reader.Match("daily-cleanup/winter-signin-entry", new Rect(120, 605, 120, 94)),
            };
        }
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted) return;
        long now = Qpc.Now;
        if (confirmed())
        {
            completion.TrySetResult();
            return;
        }
        if (deadline == 0) deadline = now + Qpc.Milliseconds(30_000);
        if (now >= deadline)
        {
            completion.TrySetException(new InvalidOperationException("未验证限定十抽签到入口或领取状态。"));
            return;
        }
        if (previous != screen.Scene)
        {
            previous = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now < nextAction) return;
        bool tapped = screen.Scene switch
        {
            GameScene.Home => screen.Tap(GameControl.Entry, touch, holdMs: 70),
            GameScene.Summon => screen.Tap(GameControl.LimitedSignIn, touch, holdMs: 70),
            _ => false,
        };
        if (tapped) nextAction = now + Qpc.Milliseconds(1500);
    }

    public void Dispose()
    {
        upright.Dispose();
        reader.Dispose();
    }
}
