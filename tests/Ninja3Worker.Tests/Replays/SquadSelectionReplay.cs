using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private const string SquadEvidence = "tests/fixtures/evidence/2026-11-26/squad-settings/";
    private const string SquadRoom = SquadEvidence + "102713-971812-create-a-room.png";
    private const string SquadList = SquadEvidence + "101842-319941-squad-list.png";
    private const string SquadReturned = SquadEvidence + "102817-879055-squad-return-room.png";
    private const string SquadHome = "tests/fixtures/evidence/2026-11-29/ocr-static/04-home.png";

    private sealed record SquadCase(string Name, int Squad, ReplayStep[] Steps, bool Missing = false, bool FromHome = false);

    private sealed class SquadReplayPolicy(int squad, string assets, OcrQueue ocr, BountySquadMemory memory, bool fromHome)
        : IFramePolicy, IDisposable
    {
        private readonly GameScreenReader reader = new(assets, navigation: true, freeAttempts: true,
            bountyBoard: true, dailyBounty: true);
        private readonly Mat rgba = new();
        private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private GameScreen screen;
        private bool begun;
        public BountySquadSelection Selection { get; } = new(squad, ocr, memory: memory, fromHome: fromHome);
        public Task Completion => completion.Task;

        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
        {
            GameScreenReader.CopyUpright(pixels, rgba);
            screen = Selection.Active && BountySquadSelection.ActiveOverlay(rgba)
                ? new(stamp, GameScene.Unknown) : reader.ReadDailyBounty(stamp, rgba);
            Selection.Observe(stamp, rgba);
        }

        public void Decide(FrameStamp stamp, TouchLoop touch)
        {
            if (completion.Task.IsCompleted) return;
            if (!begun)
            {
                Selection.Begin();
                begun = true;
            }
            try
            {
                Selection.Update(screen, touch);
                if (!Selection.Enabled || Selection.Confirmed) completion.TrySetResult();
            }
            catch (Exception error) { completion.TrySetException(error); }
        }

        public void Dispose()
        {
            Selection.Dispose();
            rgba.Dispose();
            reader.Dispose();
        }
    }

    private static SquadCase[] SquadCases()
    {
        ReplayStep[] enter = [new(SquadRoom, 420, 660), new(SquadEvidence + "102730-473702-room-deploy.png", 490, 663),
            new(SquadEvidence + "102744-459640-room-squad.png", 360, 680)];
        return [
            new("disabled", 0, [new(SquadRoom)]),
            new("equip-one", 1, [.. enter, new(SquadList, 397, 196),
                new(SquadEvidence + "101951-883315-choose-one.png", 825, 612),
                new(SquadEvidence + "102004-320085-apply-one.png", 1135, 680),
                new(SquadEvidence + "102026-648060-enable-one.png", 810, 530),
                new(SquadEvidence + "102057-849922-confirm-enable-one.png", 45, 35), new(SquadReturned)]),
            new("already-active-two", 2, [.. enter, new(SquadList, 825, 612),
                new(SquadEvidence + "101759-082887-home-squad.png", 45, 35), new(SquadReturned)]),
            new("before-entry-already-active-two", 2, [new(SquadHome, 154, 646),
                new(SquadEvidence + "101759-082887-home-squad.png", 360, 680), new(SquadList, 825, 612),
                new(SquadEvidence + "101759-082887-home-squad.png", 45, 35), new(SquadHome)], FromHome: true),
            new("missing-twenty", 20, [.. enter, new(SquadList)], Missing: true)
        ];
    }

    private static async Task MissingSquad(Task completion, int squad)
    {
        try { await completion; }
        catch (InvalidOperationException error) when (error.Message.Contains($"小队 {squad} 不存在")) { return; }
        throw new InvalidOperationException("A missing squad must fail without creating a scheme.");
    }

    private static object VerifySquadButtons(string repository)
    {
        using var list = Cv2.ImRead(Path.Combine(repository, SquadList));
        using var bgra = list.CvtColor(ColorConversionCodes.BGR2BGRA);
        var buttons = BountySquadSelection.ReadButtons(bgra);
        if (!buttons.Select(button => button.Slot).SequenceEqual(Enumerable.Range(0, 11)) ||
            !buttons.Where(button => button.Selected).Select(button => button.Slot).SequenceEqual([1]))
            throw new InvalidDataException("The real eleven-squad list or its selected second scheme was misread.");
        using var chosen = Cv2.ImRead(Path.Combine(repository, SquadEvidence + "101951-883315-choose-one.png"));
        using var chosenBgra = chosen.CvtColor(ColorConversionCodes.BGR2BGRA);
        if (!BountySquadSelection.ReadButtons(chosenBgra).Where(button => button.Selected)
            .Select(button => button.Slot).SequenceEqual([0]))
            throw new InvalidDataException("The selected preview was not the first scheme.");

        // Fill the four empty grid positions with a recorded blue button; these are synthetic slot bounds.
        using var donor = new Mat(bgra, new Rect(297, 171, 201, 51));
        using var source = donor.Clone();
        for (int slot = 11; slot < 15; slot++)
        {
            using var target = new Mat(bgra, new Rect(297 + slot % 3 * 237, 171 + slot / 3 * 68, 201, 51));
            source.CopyTo(target);
        }
        var full = BountySquadSelection.ReadButtons(bgra);
        if (!full.Select(button => button.Slot).SequenceEqual(Enumerable.Range(0, 15)))
            throw new InvalidDataException("The synthetic fifteen-slot grid lost a row or column.");
        if (BountySquadSelection.ReadPage(bgra) is not { } single || single.Index != 0 || single.Count != 1)
            throw new InvalidDataException("The real list's single page was not confirmed.");

        using var pager = bgra.Clone();
        foreach (int selected in new[] { 0, 1 })
        {
            ClearPager();
            Diamond(625, selected == 0);
            Diamond(655, selected == 1);
            if (BountySquadSelection.ReadPage(pager) is not { } pages || pages.Index != selected || pages.Count != 2)
                throw new InvalidDataException("The synthetic two-page selection was not identified.");
        }
        ClearPager();
        Diamond(660, true);
        if (BountySquadSelection.ReadPage(pager) is not null)
            throw new InvalidDataException("An off-center indicator was accepted as the squad pager.");
        return new { recordedSlots = 11, syntheticSlots = 15, recordedPages = 1, syntheticPages = 2,
            unknownPagerRejected = true, selectedPreviewChanged = true };

        void ClearPager() => Cv2.Rectangle(pager, new Rect(450, 510, 380, 30), new Scalar(160, 110, 70, 255), -1);
        void Diamond(int x, bool selected)
        {
            Point[] corners = [new(x, 513), new(x + 10, 523), new(x, 533), new(x - 10, 523)];
            for (int i = 0; i < corners.Length; i++)
                Cv2.Line(pager, corners[i], corners[(i + 1) % corners.Length], Scalar.White, 2);
            if (selected) Cv2.Rectangle(pager, new Rect(x - 4, 519, 9, 9), Scalar.White, -1);
        }
    }

    private static object VerifySquadMemory(int squad, BountySquadSelection selection, BountySquadMemory memory,
        OcrQueue ocr)
    {
        selection.Reset();
        selection.Begin();
        if (selection.Active || !selection.Confirmed || memory.Squad != squad)
            throw new InvalidOperationException("A confirmed squad was checked again after the room reset.");
        using var shared = new BountySquadSelection(squad, ocr, memory: memory);
        shared.Begin();
        if (shared.Active || !shared.Confirmed)
            throw new InvalidOperationException("Another bounty flow did not reuse the confirmed squad.");
        memory.Forget();
        shared.Begin();
        if (!shared.Active || shared.Confirmed)
            throw new InvalidOperationException("Forgetting the equipped squad did not require a new selection.");
        shared.Reset();
        return new { roomResetReusesSquad = true, flowsShareSquad = true, forgottenSquadRechecks = true };
    }

    private static async Task<object> VerifySquadInvalidation(string repository, OcrQueue ocr)
    {
        using var image = Cv2.ImRead(Path.Combine(repository, SquadRoom));
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var selection = new BountySquadSelection(1, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var frame = new FrameStamp(1, 1, Qpc.Now);
        selection.Observe(frame, rgba);
        selection.Begin();
        if (selection.Update(new(frame, GameScene.Battle), touch) || selection.Active || selection.Confirmed)
            throw new InvalidOperationException("A battle before squad confirmation was reported as a successful switch.");
        selection.Begin();
        selection.Reset();
        if (selection.Update(new(frame, GameScene.TeamRoom), touch) || selection.Active || selection.Confirmed || device.DownCount != 0)
            throw new InvalidOperationException("Reset squad selection restored an invalidated action.");
        return new { battleInvalidated = true, resetCancelled = true, presses = device.DownCount };
    }

    private static async Task<object> VerifySquadPreflight(string repository, string assets, OcrQueue ocr)
    {
        byte[] home = Load(SquadHome);
        byte[] chat = Load("tests/fixtures/experiments/2026-11-30/regional-boss-missed/live-card.png");
        foreach (var (label, requested, equipped, firstPage) in new[]
        {
            ("地区首领", 2, 1, chat), ("A级悬赏", 2, 2, home), ("S级悬赏", 0, 1, home),
            ("家族深渊挑战", 3, 2, home), ("家族深渊领奖", 0, 2, home)
        })
        {
            var memory = new BountySquadMemory { Squad = equipped };
            using var navigation = new TaskMenuNavigation(assets, ocr, squadMemory: memory);
            using var daily = new DailySequence(_ => { }, navigation: navigation);
            int starts = 0;
            daily.Add(label, () => { Interlocked.Increment(ref starts); return null; }, squad: requested);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long sequence = 0;
            if (firstPage == chat)
            {
                await Until(chat, () => device.UpCount > 0);
                if (device.LastPoint != new ScreenPoint(1210, 450) || starts != 0)
                    throw new InvalidOperationException("Regional recruitment was not gated before returning to the home page.");
            }
            if (requested != 0 && equipped != requested)
            {
                var squad = new ScreenPoint(154, 646);
                await Until(home, () => device.Presses.Contains(squad));
                if (starts != 0 || !navigation.PreparingSquad)
                    throw new InvalidOperationException($"{label} started before squad confirmation.");
                // Emulate the selector's confirmed result to exercise the scheduler handoff separately.
                memory.Squad = requested;
            }
            int presses = device.DownCount;
            await Until(home, () => Volatile.Read(ref starts) > 0);
            if (navigation.PreparingSquad || device.DownCount != presses)
                throw new InvalidOperationException($"{label} reopened squad selection after the entry gate.");

            async Task Until(byte[] pixels, Func<bool> observed)
            {
                var deadline = DateTime.UtcNow.AddSeconds(6);
                while (!observed())
                {
                    if (DateTime.UtcNow >= deadline || !touch.TryStamp(++sequence, out var stamp))
                        throw new TimeoutException($"{label} preflight replay timed out. Presses: {string.Join(',', device.Presses)}");
                    daily.Recognize(stamp, pixels);
                    daily.Decide(stamp, touch);
                    if (touch.Fault is { } fault) throw fault;
                    await Task.Delay(25);
                }
            }
        }

        var inviteFrame = Load("tests/fixtures/evidence/2026-12-01/bounty-invitation/rank-invite.png");
        var inviteMessages = new List<string>();
        using var inviteNavigation = new TaskMenuNavigation(assets, ocr, _ => true, inviteMessages.Add,
            bountySquadReady: () => false);
        var inviteDevice = new MockTouch();
        using var inviteTouch = new TouchLoop(inviteDevice);
        await inviteTouch.Initialized;
        for (long sequence = 1; sequence <= 160 && inviteDevice.DownCount == 0; sequence++)
        {
            if (!inviteTouch.TryStamp(sequence, out var stamp)) throw new InvalidOperationException("Invite replay paused.");
            inviteNavigation.Recognize(stamp, inviteFrame);
            inviteNavigation.HandleIncoming(stamp, inviteTouch);
            await Task.Delay(25);
        }
        if (inviteDevice.LastPoint is not { X: >= 463 and <= 479, Y: >= 517 and <= 533 } ||
            !inviteMessages.Any(message => message.StartsWith("尚未在主页确认悬赏小队", StringComparison.Ordinal)))
            throw new InvalidOperationException("A configured bounty invitation was not declined before squad confirmation.");

        using var preset = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Rectangle(preset, new Rect(470, 454, 16, 6), Scalar.White, -1);
        OcrQueue.Word[] words = [new("默认方案", 588, 263, 104, 26),
            new("默认方案是否切换至该方案", 490, 339, 300, 28), new("默认切换不再提示", 85, 415, 165, 30),
            new("确定", 800, 444, 50, 24), new("取消", 450, 444, 50, 24)];
        using var changed = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        if (PresetSwitch.ConfirmPoint(words) != new ScreenPoint(825, 456) ||
            PresetSwitch.CancelPoint(words, preset, preset) != new ScreenPoint(475, 456) ||
            PresetSwitch.CancelPoint(words, preset, changed) is not null)
            throw new InvalidOperationException("The default preset guard did not keep a confirmed squad through a fresh cancellation.");
        return new { verified = true, gatesRegionalBountyAndAbyss = true, reusesEquippedSquad = true,
            preservesCurrentWhenDisabled = true, declinesUnpreparedInvite = true, cancelsDefaultPreset = true };

        byte[] Load(string relative)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, relative));
            return SimulationReplay.ToCapture(image);
        }
    }
}
