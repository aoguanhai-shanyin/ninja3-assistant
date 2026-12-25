using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class PresetConfirmation(OcrQueue ocr, IFramePolicy? downstream = null, bool networkOnly = false,
    string? systemAssets = null, Action<string>? status = null, Action? presetChanged = null,
    Func<bool>? keepPreparedSquad = null, bool handleChannelPromotion = false,
    Func<Task>? restartGame = null, int restartGraceMs = 18_000, Action? winterSignInConfirmed = null,
    bool autoReconnect = true)
    : IFramePolicy, IDisposable
{
    private enum Modal { None, Preset, Update, ResourceDownload, Network, Login, LoginTransition, FamilyBossInvite,
        ChannelPromotion, WinterCalendar, WinterGift, FestivalFree, FestivalClose, FestivalReward }

    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat difference = new();
    private readonly TaskCompletionSource<bool> completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameStamp? request;
    private long startedAt;
    private long nextAction;
    private int clearFrames;
    private Modal current;
    private Modal owned;
    private bool pressed;
    private readonly GameScreenReader? controls = systemAssets is null ? null : new(systemAssets, systemControlsOnly: true);
    private LoginPage? loginPage;
    private ScreenPoint? declineButton;
    private ScreenPoint? downloadButton;
    private ScreenPoint? restartButton;
    private long restartDeadline;
    private bool restartTried;
    private Task? relaunch;
    private ScreenPoint? winterChoice;
    private ScreenPoint? winterGift;
    private bool signInReported;
    private long winterClaimUntil;
    private long festivalClaimUntil;
    private ScreenPoint? festivalTarget;
    private ScreenPoint? priorFestivalTarget;
    private ScreenPoint? promotionClose;
    private (Modal Dialog, Task<bool> Pressed, bool SwitchedPreset)? pendingPress;
    private bool acceptingFamilyBoss;
    private bool acceptedFamilyBoss;
    private bool waitingForGame;
    private bool waitingForUpdate;
    private long nextMenuCheck;
    private long loginRetryAt;
    private long networkRetryAt;
    private long reconnectUntil;
    private int networkRetryMs;
    private bool channelLoginError;

    public Task<bool> Completion => completion.Task;
    // Keep the modal in control while waiting for manual recovery. The task underneath must not tap through it.
    private bool ManualReconnect => current == Modal.Network && !autoReconnect && !networkOnly;
    // The popup can outlive the touch receipt and mask the guest's capture mode.
    private bool HandlingFamilyInvitation => acceptingFamilyBoss || current == Modal.FamilyBossInvite &&
        (!pressed || acceptedFamilyBoss) && Qpc.Now - startedAt < Qpc.Milliseconds(5000);
    public int CaptureRate => HandlingFamilyInvitation ? FrameLoop.FullRate :
        current == Modal.None ? downstream?.CaptureRate ?? FrameLoop.FullRate : FrameLoop.MenuRate;
    public CaptureContext CaptureMode => HandlingFamilyInvitation ? CaptureContext.Responsive :
        current == Modal.None ? downstream?.CaptureMode ?? CaptureContext.Work : CaptureContext.Work;

    public unsafe void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        fixed (byte* address = pixels)
        {
            using var raw = Mat.FromPixelData(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, (nint)address);
            downloadButton = null;
            if (!networkOnly && downstream is not null && controls is not null && GameScreenReader.MayShowResourceUpdate(raw))
            {
                Cv2.Flip(raw, rgba, FlipMode.X);
                downloadButton = controls.ReadResourceUpdate(rgba);
            }
            current = downloadButton.HasValue ? Modal.ResourceDownload :
                networkOnly ? (NetworkVisible(raw) ? Modal.Network : Modal.None) :
                PresetSwitch.IsVisible(raw, rgba: true, bottomUp: true) ? Modal.Preset :
                downstream is null ? Modal.None :
                BannerVisible(raw, 259, 265, 452, 457) ? Modal.Update :
                NetworkVisible(raw) ? Modal.Network : Modal.None;
            if (current is not (Modal.None or Modal.ResourceDownload) && !ManualReconnect)
            {
                Cv2.Flip(raw, rgba, FlipMode.X);
                Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            }
            else if (current == Modal.None && controls is not null && TeamInviteButtonsVisible(pixels))
            {
                Cv2.Flip(raw, rgba, FlipMode.X);
                if ((declineButton = controls.ReadFamilyBossDecline(rgba)).HasValue)
                    current = Modal.FamilyBossInvite;
            }
            if (current == Modal.None && handleChannelPromotion &&
                (promotionClose = LoginPage.ChannelPromotionClose(raw)).HasValue)
                current = Modal.ChannelPromotion;
            if (current == Modal.None && controls is not null && LoginPage.AccountSignInInProgress(raw))
            {
                waitingForGame = true;
                current = Modal.LoginTransition;
            }
            else if (current == Modal.None && controls is not null && LoginPage.MayBeVisible(raw))
            {
                Cv2.Flip(raw, rgba, FlipMode.X);
                if ((loginPage = controls.ReadLoginPage(stamp, rgba)).HasValue)
                    current = Modal.Login;
            }
            restartButton = current == Modal.Update ? controls?.ReadRestartUpdate(rgba) : null;
            if (restartButton is null && current != Modal.Update)
                restartDeadline = 0;
            winterChoice = null;
            winterGift = null;
            if (current == Modal.None && downstream is not null && controls is not null)
            {
                if ((winterClaimUntil > stamp.CapturedAt || owned == Modal.WinterGift ||
                    pendingPress is { Dialog: Modal.WinterCalendar, SwitchedPreset: true }) &&
                    TenDaySignInPage.RewardMayBeVisible(raw))
                {
                    Cv2.Flip(raw, rgba, FlipMode.X);
                    winterGift = controls.ReadWinterGift(rgba);
                    if (winterGift.HasValue) current = Modal.WinterGift;
                }
                if (current == Modal.None && TenDaySignInPage.MayBeVisible(raw))
                {
                    Cv2.Flip(raw, rgba, FlipMode.X);
                    if (controls.ReadWinterSignIn(rgba, out winterChoice))
                        current = Modal.WinterCalendar;
                }
                if (current == Modal.None && (festivalClaimUntil > stamp.CapturedAt ||
                    pendingPress is { Dialog: Modal.FestivalFree }) && TenDaySignInPage.RewardMayBeVisible(raw))
                {
                    Cv2.Flip(raw, rgba, FlipMode.X);
                    if ((festivalTarget = controls.ReadFestivalReward(rgba)).HasValue)
                        current = Modal.FestivalReward;
                }
                if (current == Modal.None && GameScreenReader.MayShowFestivalGift(raw))
                {
                    Cv2.Flip(raw, rgba, FlipMode.X);
                    if (controls.ReadFestivalGift(stamp, rgba) is { } gift)
                    {
                        // If the button never changes after a delivered tap, leave via the verified X.
                        bool timeout = festivalClaimUntil != 0 && stamp.CapturedAt >= festivalClaimUntil;
                        current = gift.Entry.HasValue && !timeout ? Modal.FestivalFree : Modal.FestivalClose;
                        festivalTarget = current == Modal.FestivalFree ? gift.Entry : gift.Back;
                    }
                }
            }
            if (relaunch is { IsCompleted: false })
                current = Modal.LoginTransition;
            if (current == Modal.None && pendingPress is { Dialog: Modal.ResourceDownload or Modal.Update or Modal.Network })
                current = Modal.LoginTransition;
            if (current == Modal.None && controls is not null &&
                (waitingForGame || waitingForUpdate || stamp.CapturedAt < reconnectUntil))
            {
                if (stamp.CapturedAt >= nextMenuCheck)
                {
                    Cv2.Flip(raw, rgba, FlipMode.X);
                    bool home = controls.ReadLoginHome(rgba);
                    if (home || downstream is DailySequence daily && daily.HasLoginDestination(stamp, pixels))
                    {
                        waitingForGame = false;
                        waitingForUpdate = false;
                        loginRetryAt = 0;
                        networkRetryAt = reconnectUntil = 0;
                        networkRetryMs = 0;
                        restartTried = false;
                        if (home) status?.Invoke("已进入游戏主页。");
                    }
                    nextMenuCheck = stamp.CapturedAt + Qpc.Milliseconds(250);
                }
                if (waitingForUpdate || (waitingForGame || stamp.CapturedAt < reconnectUntil) && downstream is DailySequence)
                    current = Modal.LoginTransition;
            }
        }
        // The first room frame can precede consumption of the touch receipt. Do not
        // let the interrupted policy claim it or lose its eligibility for handoff.
        if (current == Modal.None && !acceptingFamilyBoss)
            downstream?.Recognize(stamp, pixels);
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        long now = Qpc.Now;
        if (relaunch is { IsCompleted: true } launch)
        {
            relaunch = null;
            if (launch.IsFaulted)
                status?.Invoke($"无法重新打开游戏：{launch.Exception!.GetBaseException().Message}");
        }
        if (pendingPress is { } sentAction && sentAction.Pressed.IsCompleted)
        {
            if (sentAction.Pressed.IsCompletedSuccessfully && sentAction.Pressed.Result)
            {
                if (sentAction.Dialog == Modal.Preset && sentAction.SwitchedPreset && !pressed) presetChanged?.Invoke();
                // A slow SDK receipt still counts for the action it belongs to,
                // but must not mark a newly opened dialog as already pressed.
                bool sameDialog = owned == sentAction.Dialog;
                if (sameDialog || downstream is null) pressed = true;
                if (sentAction.Dialog is Modal.ResourceDownload or Modal.Update)
                {
                    waitingForUpdate = true;
                    nextMenuCheck = 0;
                    if (sentAction.Dialog == Modal.Update && current == Modal.Update && restartButton is not null)
                        restartDeadline = now + Qpc.Milliseconds(restartGraceMs);
                    status?.Invoke(sentAction.Dialog == Modal.ResourceDownload
                        ? "已确认下载更新资源，等待进入游戏。" : "已确认重启客户端，等待游戏更新。");
                }
                else if (sentAction.Dialog == Modal.Login)
                {
                    waitingForGame = true;
                    nextMenuCheck = 0;
                    // The SDK briefly returns to the enabled button between sign-in and the game loading screen.
                    loginRetryAt = now + Qpc.Milliseconds(12_000);
                    status?.Invoke("已点击登录，等待进入游戏。");
                }
                else if (sentAction.Dialog == Modal.Network && !networkOnly)
                {
                    // A failed connection briefly hides the prompt, which resets
                    // nextAction. Back off across those transitions, not other UI.
                    networkRetryMs = networkRetryAt == 0 || now - networkRetryAt > Qpc.Milliseconds(60_000)
                        ? 6000 : Math.Min(networkRetryMs * 2, 60_000);
                    networkRetryAt = now + Qpc.Milliseconds(networkRetryMs);
                    // A reconnect may return directly to a battle unknown to the menu reader.
                    // Suppress transient loading frames without waiting forever for a home screen.
                    if (downstream is DailySequence)
                    {
                        reconnectUntil = now + Qpc.Milliseconds(6000);
                        nextMenuCheck = 0;
                    }
                    status?.Invoke($"已点击网络提示，等待游戏恢复连接。若仍有异常，{networkRetryMs / 1000} 秒后重试。");
                }
                else if (sentAction.Dialog == Modal.FamilyBossInvite)
                {
                    if (acceptingFamilyBoss && downstream is DailySequence dailyFamily)
                    {
                        acceptedFamilyBoss = sameDialog;
                        dailyFamily.AcceptFamilyBossInvitation();
                        status?.Invoke("已同意族员的家族首领邀请，等待进入队伍。");
                    }
                    else status?.Invoke("已拒绝家族BOSS组队邀请，继续当前任务。");
                }
                else if (sentAction.Dialog == Modal.WinterGift)
                {
                    winterClaimUntil = 0;
                    // Login calendars can disappear directly into the home screen.
                    // The verified ticket popup is the receipt in this case.
                    ConfirmSignIn();
                }
                else if (sentAction.Dialog == Modal.WinterCalendar && sentAction.SwitchedPreset)
                    winterClaimUntil = now + Qpc.Milliseconds(15_000);
                else if (sentAction.Dialog == Modal.FestivalFree)
                {
                    festivalClaimUntil = now + Qpc.Milliseconds(10_000);
                    status?.Invoke("节日礼包 · 已点击免费领取，等待游戏确认。");
                }
                else if (sentAction.Dialog == Modal.FestivalReward)
                    status?.Invoke("节日礼包 · 已确认领取奖励。");
                else if (sentAction.Dialog == Modal.FestivalClose)
                {
                    status?.Invoke(festivalClaimUntil != 0 && now >= festivalClaimUntil
                        ? "节日礼包 · 未确认免费领取结果，已点击关闭。"
                        : "节日礼包 · 免费档已售罄，已点击关闭。");
                    festivalClaimUntil = 0;
                }
                else if (sentAction.Dialog == Modal.ChannelPromotion)
                    status?.Invoke("已点击关闭 4399 渠道推广弹窗。");
                if (sameDialog)
                    nextAction = now + Qpc.Milliseconds(sentAction.Dialog switch
                    {
                        Modal.ResourceDownload or Modal.WinterCalendar or Modal.WinterGift => 0,
                        Modal.FestivalReward or Modal.FestivalClose => 1500,
                        Modal.Update when restartButton is not null => 0,
                        Modal.Preset => 700, Modal.FamilyBossInvite => 900, _ => 6000
                    });
            }
            pendingPress = null;
            acceptingFamilyBoss = false;
        }
        if (current == Modal.None)
        {
            if (festivalClaimUntil != 0 && now >= festivalClaimUntil) festivalClaimUntil = 0;
            signInReported = false;
            if (acceptingFamilyBoss) return;
            if (owned != Modal.None)
            {
                owned = Modal.None;
                touch.ChangeScene(stamp);
                return;
            }
            if (downstream is null && ++clearFrames == 3)
                completion.TrySetResult(pressed);
            downstream?.Decide(stamp, touch);
            return;
        }

        clearFrames = 0;
        if (downstream is null && startedAt != 0 && (networkOnly || owned == current) &&
            now - startedAt > Qpc.Milliseconds(8_000))
            throw new InvalidOperationException(current switch
            {
                Modal.Preset => "无法确认默认方案弹窗已关闭。",
                Modal.Update => "无法确认游戏客户端更新弹窗已关闭。",
                _ => "游戏断线提示尚未关闭。"
            });
        if (current is Modal.Login or Modal.LoginTransition or Modal.Network or Modal.Update or Modal.ResourceDownload or Modal.ChannelPromotion && downstream is DailySequence daily)
            daily.WaitForLogin();
        if (owned != current)
        {
            owned = current;
            priorFestivalTarget = festivalTarget;
            acceptedFamilyBoss = false;
            // A one-shot network check owns one deadline, even if the prompt flickers.
            if (!networkOnly || startedAt == 0)
            {
                pressed = false;
                startedAt = now;
            }
            request = null;
            nextAction = 0;
            if (current is Modal.Network or Modal.Update or Modal.ResourceDownload)
                loginRetryAt = 0;
            touch.ChangeScene(stamp);
            if (ManualReconnect) status?.Invoke("断线重连已关闭，等待手动处理网络提示。");
            return;
        }
        if (ManualReconnect || current == Modal.LoginTransition || pendingPress is not null || now < nextAction || networkOnly && pressed ||
            current == Modal.Network && now < networkRetryAt ||
            current == Modal.Login && loginRetryAt != 0 &&
            (now < loginRetryAt || now - startedAt < Qpc.Milliseconds(1500)))
            return;
        if (current is Modal.FestivalFree or Modal.FestivalClose or Modal.FestivalReward)
        {
            if (priorFestivalTarget != festivalTarget)
            {
                priorFestivalTarget = festivalTarget;
                return;
            }
            if (current == Modal.FestivalFree && festivalClaimUntil != 0 ||
                current == Modal.FestivalReward && festivalClaimUntil <= now) return;
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (festivalTarget is { } festivalPoint && new GameScreen(stamp, GameScene.FestivalGift)
                .TapAt(festivalPoint, touch, holdMs: 70, pressed: receipt))
                pendingPress = (current, receipt.Task, false);
            return;
        }
        if (current is Modal.WinterCalendar or Modal.WinterGift)
        {
            bool mayClaim = winterSignInConfirmed is not null;
            bool claim = current == Modal.WinterCalendar && mayClaim && winterChoice.HasValue;
            if (current == Modal.WinterCalendar && mayClaim && winterChoice is null)
            {
                if (winterClaimUntil != 0) pressed = false;
                winterClaimUntil = 0;
                ConfirmSignIn();
            }
            // A received tap is not a reward. If nothing changed, close the
            // verified calendar once the receipt expires; the task can retry.
            if (pressed)
            {
                if (current != Modal.WinterCalendar || winterClaimUntil == 0 || winterClaimUntil > now) return;
                claim = false;
                winterClaimUntil = 0;
            }
            else if (claim && winterClaimUntil > now) return;
            ScreenPoint? action = current == Modal.WinterGift ? winterGift :
                claim ? winterChoice : TenDaySignInPage.Close;
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (action is { } winterPoint && new GameScreen(stamp, GameScene.TenDaySignIn)
                .TapAt(winterPoint, touch, holdMs: 70, pressed: receipt))
                pendingPress = (current, receipt.Task, claim);
            return;
        }
        if (current == Modal.ChannelPromotion)
        {
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (promotionClose is { } close && new GameScreen(stamp, GameScene.Unknown)
                .TapAt(close, touch, holdMs: 70, pressed: receipt))
                pendingPress = (current, receipt.Task, false);
            return;
        }
        if (current == Modal.Update && restartButton is { } restart)
        {
            if (!pressed && !restartTried)
            {
                var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (new GameScreen(stamp, GameScene.ClientUpdate).TapAt(restart, touch, holdMs: 70, pressed: receipt))
                    pendingPress = (current, receipt.Task, false);
            }
            else if (!restartTried && restartDeadline != 0 && now >= restartDeadline && restartGame is not null)
            {
                restartTried = true;
                restartDeadline = 0;
                touch.ChangeScene(stamp);
                status?.Invoke("重启按钮已点击，但更新提示仍在；正在重新打开当前游戏。");
                relaunch = restartGame();
            }
            return;
        }
        if (current == Modal.ResourceDownload)
        {
            if (!pressed && downloadButton is { } confirm)
            {
                var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (new GameScreen(stamp, GameScene.ClientUpdate).TapAt(confirm, touch, holdMs: 70, pressed: receipt))
                    pendingPress = (current, receipt.Task, false);
            }
            return;
        }
        if (current is Modal.Login or Modal.FamilyBossInvite)
        {
            // Entry may take longer than the tap cooldown. Never reverse a confirmed acceptance.
            if (current == Modal.FamilyBossInvite && acceptedFamilyBoss) return;
            ScreenPoint? familyButton = declineButton;
            if (current == Modal.FamilyBossInvite && downstream is DailySequence { CanAcceptFamilyBossInvitation: true } &&
                controls?.IsFamilyBossMemberInvitation() == true)
            {
                familyButton = controls.AcceptTeamInvitation();
                acceptingFamilyBoss = familyButton is not null;
            }
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            bool submitted = current == Modal.Login
                ? loginPage is { } login && login.EnterSelectedServer(touch, receipt)
                : familyButton is { } button && new GameScreen(stamp, GameScene.TeamInvitation)
                    .TapAt(button, touch, holdMs: 70, pressed: receipt);
            if (submitted) pendingPress = (current, receipt.Task, false);
            else acceptingFamilyBoss = false;
            return;
        }
        if (current == Modal.Update && pressed) return;
        var result = ocr.TakeConfirmed(stamp, item => request == item.Frame &&
            (current != Modal.Preset || PresetSwitch.SameDialog(evidence, bgra, difference)));
        if (result is not null || request is { } sent &&
            (stamp.Generation != sent.Generation || ocr.RequestExpired(sent, now, 950)))
            request = null;
        if (result?.Error is { } error)
            throw new InvalidOperationException("无法识别游戏弹窗。", error);
        bool keepSquad = current == Modal.Preset && keepPreparedSquad?.Invoke() == true;
        if (result is { } observed && DialogPoint(observed.Words, keepSquad) is { } point)
        {
            var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var scene = current switch
            {
                Modal.Network => GameScene.NetworkError, Modal.Update => GameScene.ClientUpdate, _ => GameScene.DefaultPreset
            };
            if (new GameScreen(stamp, scene)
                .TapAt(point, touch, holdMs: 70, pressed: receipt))
                pendingPress = (current, receipt.Task, current == Modal.Preset && !keepSquad);
            return;
        }
        if (request is null)
        {
            bgra.CopyTo(evidence);
            if (current == Modal.Network)
            {
                // The channel login dialog includes a per-request identifier below the reason.
                if (channelLoginError)
                {
                    Cv2.Rectangle(evidence, new Rect(265, 356, 750, 54), Scalar.White, -1);
                    ocr.Submit(stamp, current.ToString(), evidence, new Rect(258, 208, 762, 304));
                }
                else ocr.Submit(stamp, current.ToString(), evidence, new Rect(340, 240, 600, 350));
            }
            else ocr.Submit(stamp, current.ToString(), bgra);
            request = stamp;
        }
    }

    private ScreenPoint? DialogPoint(OcrQueue.Word[] words, bool keepSquad)
    {
        if (current == Modal.Preset)
            return keepSquad ? PresetSwitch.CancelPoint(words, evidence, bgra) : PresetSwitch.ConfirmPoint(words);
        if (current == Modal.Network)
            return LoginPage.NetworkButton(Read);
        if (Read("游[戏蜮]有更新", new(485, 282, 305, 67)) is null ||
            Read("重启客户端进行游[戏蜮]更新", new(420, 360, 445, 70)) is null)
            return null;
        return Read("^重启客户端$", new(510, 484, 265, 68))?.Center;

        OcrLabels.Hit? Read(string pattern, Rect area)
        {
            var hits = OcrLabels.Find(words, pattern, area);
            // On white channel dialogs the bright mask compares mostly background.
            return hits.Length == 1 &&
                ((current != Modal.Network || !channelLoginError) && OcrLabels.SameGlyphs(evidence, bgra, hits[0].Bounds, 5) ||
                 OcrLabels.SameGlyphs(evidence, bgra, hits[0].Bounds, 5, dark: true)) ? hits[0] : null;
        }
    }

    private unsafe bool NetworkVisible(Mat raw)
    {
        channelLoginError = LoginPage.EmptyLoginResponseVisible(raw);
        if (channelLoginError) return true;
        if (!BannerVisible(raw, 241, 249, 467, 476) && !BannerVisible(raw, 249, 253, 464, 469))
            return false;
        // The same borders appear on squad and team dialogs. A four-character
        // network title has white strokes on both sides of their shorter 提示.
        return TitleInk(568) && TitleInk(675);

        bool TitleInk(int left)
        {
            int ink = 0;
            for (int y = 264; y < 303; y += 3)
            {
                Vec4b* row = (Vec4b*)raw.Ptr(FrameLoop.Height - 1 - y);
                for (int x = left; x < left + 37; x += 3)
                {
                    var p = row[x];
                    int low = Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
                    int high = Math.Max(p.Item0, Math.Max(p.Item1, p.Item2));
                    if (low > 130 && high - low < 30 && ++ink >= 8) return true;
                }
            }
            return false;
        }
    }

    private static unsafe bool BannerVisible(Mat raw, int top, int afterTop, int bottom, int afterBottom)
    {
        Vec4b* middle = (Vec4b*)raw.Ptr(719 - 350);
        if (!Panel(middle[100]) || !Panel(middle[1180]))
            return false;
        return HasBorder(top, afterTop) && HasBorder(bottom, afterBottom);

        static bool Panel(Vec4b p) => p.Item0 < 65 && p.Item1 < 65 && p.Item2 < 65 && p.Item2 > p.Item0;

        bool HasBorder(int from, int to)
        {
            for (int y = from; y < to; y++)
            {
                Vec4b* row = (Vec4b*)raw.Ptr(719 - y);
                int white = 0;
                for (int x = 25; x < 1255; x += 40)
                    if (row[x].Item0 >= 230 && row[x].Item1 >= 230 && row[x].Item2 >= 230)
                        white++;
                if (white >= 28)
                    return true;
            }
            return false;
        }
    }

    internal static bool TeamInviteButtonsVisible(ReadOnlySpan<byte> pixels)
    {
        const int row = (FrameLoop.Height - 1 - 523) * FrameLoop.Width;
        return (Blue(pixels, (row + 401) * 4) || Blue(pixels, (row + 529) * 4)) &&
            (Yellow(pixels, (row + 747) * 4) || Yellow(pixels, (row + 867) * 4));

        static bool Blue(ReadOnlySpan<byte> value, int at) =>
            value[at + 2] > value[at] + 60 && value[at + 1] > value[at] + 35;
        static bool Yellow(ReadOnlySpan<byte> value, int at) =>
            value[at] > 195 && value[at + 1] > value[at + 2] + 65;
    }

    private void ConfirmSignIn()
    {
        if (signInReported) return;
        signInReported = true;
        winterSignInConfirmed?.Invoke();
    }

    public void Dispose()
    {
        controls?.Dispose();
        difference.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
    }
}
