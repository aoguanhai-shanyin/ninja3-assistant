using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class LimitedSignIn(string assets, OcrQueue ocr) : IActivity<LimitedOutcome>
{
    public static IActivity<LimitedOutcome> Create(string assets, OcrQueue ocr) =>
        new LimitedSignIn(assets, ocr);

    private readonly GameScreenReader reader = new(assets, limited: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat pendingImage = new();
    private readonly Mat difference = new();
    private readonly TaskCompletionSource<LimitedOutcome> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private GameScene lastScene;
    private long lastGeneration;
    private long sceneStart;
    private long nextAction;
    private bool anniversaryChecked;
    private bool anniversaryUnavailable;
    private FrameStamp? request;
    private ScreenPoint? lastClaim;
    private GameScene lastClaimScene;

    public Task<LimitedOutcome> Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels) =>
        screen = reader.ReadMuMu(stamp, pixels, rgba);

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (completion.Task.IsCompleted)
            return;
        long now = Qpc.Now;
        if (lastGeneration != stamp.Generation)
        {
            lastGeneration = stamp.Generation;
            sceneStart = now;
            request = null;
        }
        if (lastScene != screen.Scene)
        {
            lastScene = screen.Scene;
            touch.ChangeScene(stamp);
            return;
        }
        if (now - sceneStart > Qpc.Milliseconds(30_000))
        {
            completion.TrySetException(new InvalidOperationException("未确认限时签到界面或领取结果。"));
            return;
        }
        if (now < nextAction)
            return;

        if (screen.Is(GameScene.Anniversary) && !anniversaryChecked)
        {
            if (AnniversaryReward(rgba) is { } reward)
            {
                Claim(touch, reward, now);
                return;
            }
        }
        else if (Navigate(touch))
        {
            Defer(now);
            return;
        }
        if (screen.Scene is GameScene.Home or GameScene.Summon or GameScene.Anniversary or GameScene.TenDaySignIn)
            ReadText(stamp, touch, now);
    }

    private bool Navigate(TouchLoop touch) => screen.Scene switch
    {
        GameScene.Guide => screen.Tap(GameControl.Entry, touch, holdMs: 70),
        GameScene.Reward => screen.Tap(GameControl.ConfirmResult, touch, holdMs: 70),
        GameScene.Home when !anniversaryChecked && !anniversaryUnavailable =>
            screen.Tap(GameControl.LimitedSignIn, touch, holdMs: 70),
        GameScene.Home => screen.Tap(GameControl.Entry, touch, holdMs: 70),
        GameScene.Summon when anniversaryChecked || anniversaryUnavailable =>
            screen.Tap(GameControl.LimitedSignIn, touch, holdMs: 70),
        GameScene.SilverVault or GameScene.GoldVault or GameScene.CurseRefinement when anniversaryChecked || anniversaryUnavailable =>
            screen.TapAt(new(140, 155), touch, holdMs: 70),
        GameScene.TenDaySignIn => false,
        _ => screen.Tap(GameControl.Back, touch, holdMs: 70)
    };

    private void ReadText(FrameStamp stamp, TouchLoop touch, long now)
    {
        Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
        var result = ocr.TakeConfirmed(stamp, item =>
        {
            if (request != item.Frame)
                return false;
            Cv2.Absdiff(pendingImage, bgra, difference);
            var delta = Cv2.Mean(difference);
            return (delta.Val0 + delta.Val1 + delta.Val2) / 3 < 9;
        });
        if (result is not null || request is { } sent && ocr.RequestExpired(sent, now, 850))
            request = null;
        if (result?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (result is { } current)
        {
            string text = Compact(current.Text ?? "");
            switch (screen.Scene)
            {
                case GameScene.Home when !anniversaryChecked && !anniversaryUnavailable:
                    if (FindText(current.Words, AnniversaryEntry(), new(80, 130, 250, 470)) is { } entry)
                    {
                        if (screen.TapAt(entry, touch, holdMs: 70))
                            Defer(now);
                    }
                    else if (screen.Entry is not null)
                        anniversaryUnavailable = true;
                    return;
                case GameScene.Summon when anniversaryChecked || anniversaryUnavailable:
                    if (FindText(current.Words, TenDayEntry(), new(0, 600, 580, 116)) is { } signIn &&
                        screen.TapAt(signIn, touch, holdMs: 70))
                        Defer(now);
                    return;
                case GameScene.Anniversary:
                    if (AnniversaryDay().IsMatch(text) || text.Contains("已领取", StringComparison.Ordinal))
                    {
                        anniversaryChecked = true;
                        lastClaim = null;
                    }
                    break;
                case GameScene.TenDaySignIn:
                    var cards = MonthlySignIn.ReadCards(current.Words, 260, 190, 10, out var visible);
                    if (visible.Count < 3)
                        break;
                    foreach (ScreenPoint label in cards.Values)
                    {
                        if (!TenDaySignInPage.CanClaim(bgra, label))
                            continue;
                        ScreenPoint card = new(label.X, Math.Min(label.Y + 90, 670));
                        if (!reader.IsLimitedSignInClaimed(card))
                        {
                            Claim(touch, card, now);
                            return;
                        }
                    }
                    if (anniversaryUnavailable || anniversaryChecked)
                        completion.TrySetResult(new(anniversaryChecked, true));
                    else if (screen.Tap(GameControl.Back, touch, holdMs: 70))
                        Defer(now);
                    return;
            }
        }
        if (request is null)
        {
            bgra.CopyTo(pendingImage);
            ocr.Submit(stamp, "limited-sign-in", bgra);
            request = stamp;
        }
    }

    private void Claim(TouchLoop touch, ScreenPoint point, long now)
    {
        if (lastClaimScene == screen.Scene && lastClaim is { } prior &&
            Math.Abs(point.X - prior.X) <= 4 && Math.Abs(point.Y - prior.Y) <= 10)
            return;
        if (screen.TapAt(point, touch, holdMs: 70))
        {
            lastClaim = point;
            lastClaimScene = screen.Scene;
            Defer(now);
        }
    }

    internal static unsafe ScreenPoint? AnniversaryReward(Mat rgba)
    {
        ReadOnlySpan<Rect> cards = [new(90, 190, 185, 400), new(310, 200, 185, 420), new(520, 188, 240, 444)];
        foreach (Rect card in cards)
        {
            for (int x = card.X - 12; x <= card.X + 12; x++)
            {
                int white = 0;
                for (int y = card.Y; y < card.Bottom; y++)
                {
                    byte* p = (byte*)rgba.Ptr(y) + x * 4;
                    int min = Math.Min(p[0], Math.Min(p[1], p[2]));
                    int max = Math.Max(p[0], Math.Max(p[1], p[2]));
                    if (min > 205 && max - min < 55)
                        white++;
                }
                if (white > card.Height * .20)
                    return new(card.X + card.Width / 2, card.Y + card.Height / 2);
            }
        }
        return null;
    }

    private static ScreenPoint? FindText(OcrQueue.Word[] words, Regex pattern, Rect area)
    {
        var text = new System.Text.StringBuilder();
        List<ScreenPoint> positions = [];
        foreach (var word in words)
        {
            if (!area.Contains(new Point(word.Center.X, word.Center.Y)))
                continue;
            string compact = Compact(word.Text);
            text.Append(compact);
            for (int i = 0; i < compact.Length; i++)
                positions.Add(word.Center);
        }
        Match match = pattern.Match(text.ToString());
        if (!match.Success)
            return null;
        ScreenPoint first = positions[match.Index];
        ScreenPoint end = positions[match.Index + match.Length - 1];
        return new((first.X + end.X) / 2, (first.Y + end.Y) / 2);
    }

    private void Defer(long now) => nextAction = now + Qpc.Milliseconds(650);
    private static string Compact(string value) => string.Concat(value.Where(c => !char.IsWhiteSpace(c))).Replace('夭', '天');

    [GeneratedRegex("第[一二三四五六七八九十0-9]+天")]
    private static partial Regex AnniversaryDay();

    [GeneratedRegex("答[谢榭]礼")]
    private static partial Regex AnniversaryEntry();

    [GeneratedRegex("十日签[到角]?")]
    private static partial Regex TenDayEntry();

    public void Dispose()
    {
        difference.Dispose();
        pendingImage.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
    }
}
