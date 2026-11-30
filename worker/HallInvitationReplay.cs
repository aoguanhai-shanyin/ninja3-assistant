using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static async Task<object> VerifyHomeInvite152(string repository, string assets, OcrQueue ocr)
    {
        const string sample = "tests/fixtures/evidence/2026-11-24/bounty-timing-pair/guest-152/invitation/110337.571.jpg";
        using var image = Cv2.ImRead(Path.Combine(repository, sample));
        byte[] invitation = Simulation.ToCapture(image);
        foreach (char selected in new[] { 'A', 'B' })
        {
            BountyInvitation? offer = null;
            using var nav = new TaskMenuNavigation(assets, ocr, got => { offer = got; return got.Grade == selected; });
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long seq = 0;
            var until = DateTime.UtcNow.AddSeconds(6);
            while (device.DownCount == 0 && DateTime.UtcNow < until)
            {
                touch.TryStamp(++seq, out var stamp);
                nav.RecognizeIdleInvitation(stamp, invitation);
                nav.HandleIncoming(stamp, touch);
                await Task.Delay(20);
            }
            await touch.Pause();
            var expected = selected == 'A' ? new ScreenPoint(809, 525) : new ScreenPoint(471, 525);
            if (offer != new BountyInvitation('A', BountySocialGoal.Friend) || device.DownCount != 1 ||
                Math.Abs(device.LastPoint.X - expected.X) > 8 || Math.Abs(device.LastPoint.Y - expected.Y) > 8)
                throw new InvalidDataException($"Home invitation for selected {selected}: offer {offer}, pressed {device.LastPoint}.");
        }
        return new { verified = true, receivedGrade = "A", receivedSource = "friend", acceptedWithA = true, rejectedWithB = true };
    }

    private static async Task<object> VerifyHallInvite(string repository, string assets, OcrQueue ocr)
    {
        string root = Path.Combine(repository, "tests/fixtures/evidence/2026-11-23/instance-login/final-dual-release");
        string[] animation = Directory.GetFiles(Path.Combine(root, "missed-invite-185"), "*.png")
            .Where(path => string.CompareOrdinal(Path.GetFileName(path), "185801.188.png") <= 0)
            .Order(StringComparer.Ordinal).ToArray();
        if (animation.Length == 0) throw new InvalidDataException("Missing recorded hall invitation.");
        var messages = new List<string>();
        BountyInvitation? received = null;
        using var nav = new TaskMenuNavigation(assets, ocr, invite =>
        {
            received = invite;
            return invite == new BountyInvitation('A', BountySocialGoal.Friend);
        });
        using var daily = new DailySequence(messages.Add, navigation: nav, resumeInvitation: grade =>
        {
            var guest = new DailyBounty(assets, ocr, grade, null, false, false, invitedMatch: true);
            return new(guest, guest, guest.Completion, () => { });
        });
        DailyBounty? original = null;
        daily.Add("A级悬赏", () =>
        {
            original = new DailyBounty(assets, ocr, 'A', null, true, true);
            return new(original, original, original.Completion, () => { });
        });
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        using var guard = new PresetConfirmation(ocr, daily, systemAssets: assets);
        int seq = 0;
        var homeFrame = Load(Path.Combine(repository, "tests/fixtures/evidence/2026-11-23/instance-login/instance1-isolated-175003.png"));
        for (int i = 0; i < 100 && !messages.Contains("正在检查A级悬赏。"); i++)
            await Present(homeFrame);
        if (original is null || !messages.Contains("正在检查A级悬赏。"))
            throw new InvalidOperationException("The recorded home did not start the selected A bounty.");
        foreach (string file in animation)
            await Present(Load(file));
        byte[] expanded = Load(animation[^1]);
        var until = DateTime.UtcNow.AddSeconds(4);
        bool Answered() => device.Presses.Any(p => p.Y is >= 505 and <= 545);
        while (!Answered() && DateTime.UtcNow < until)
            await Present(expanded);
        ScreenPoint[] answer = device.Presses.Where(p => p.Y is >= 505 and <= 545).ToArray();
        if (answer.Length != 1 || answer[0].X is < 735 or > 890 || received != new BountyInvitation('A', BountySocialGoal.Friend))
            throw new InvalidOperationException($"Hall invitation expected acceptance. Source={received}, taps={string.Join(", ", answer)}.");
        var closed = Load(Path.Combine(root, "missed-invite-185/185801.293.png"));
        for (int i = 0; i < 30 && !messages.Any(m => m.Contains("已同意好友")); i++)
            await Present(closed);
        if (!messages.Any(m => m.Contains("已同意好友")))
            throw new InvalidOperationException("The accepted invitation did not hand off to the invited team.");
        using var expandedImage = Cv2.ImRead(animation[^1]);
        var body = new Rect(0, 145, 1280, 430);
        using var dialog = new Mat(expandedImage, body);
        foreach (var (scene, safeBackdrop) in new[] {
            ("tests/fixtures/evidence/2026-11-17/daily-exploration/112848-bounty-recruit-close.png", false),
            ("tests/fixtures/evidence/2026-11-23/instance-login/mutual-invite/instance1-183150.png", false),
            ("tests/fixtures/runtime/frame-worker/20261123-153247-recovery-bounties/153329.592.png", true) })
        {
            using var blocked = Cv2.ImRead(Path.Combine(repository, scene));
            using var area = new Mat(blocked, body);
            dialog.CopyTo(area);
            using var protectedPages = new TaskMenuNavigation(assets, ocr, _ => true);
            var mock = new MockTouch();
            using var controls = new TouchLoop(mock);
            var frame = Simulation.ToCapture(blocked);
            controls.TryStamp(1, out var safe);
            protectedPages.RecognizeActiveInvitation(safe, homeFrame, true);
            for (int i = 2; i < 40 && mock.DownCount == 0; i++)
            {
                controls.TryStamp(i, out var stamp);
                // While the overlay is expanded, the active policy still reports its previous home frame.
                if (protectedPages.RecognizeActiveInvitation(stamp, frame, true))
                    protectedPages.HandleIncoming(stamp, controls);
                await Task.Delay(20);
            }
            if (!mock.Presses.Any(p => p.Y is > 500 and < 550 &&
                (safeBackdrop ? p.X is > 735 and < 890 : p.X is > 390 and < 550)))
                throw new InvalidOperationException($"The invitation response did not match its current backdrop: {scene}.");
        }
        return new { verified = true, source = "friend", grade = "A", accepted = answer[0],
            animationFrames = animation.Length, protectedRoomAndBattle = true };

        async Task Present(byte[] pixels)
        {
            if (!touch.TryStamp(++seq, out var stamp)) throw new InvalidOperationException("Replay could not stamp frame.");
            guard.Recognize(stamp, pixels);
            guard.Decide(stamp, touch);
            await Task.Delay(20);
        }

        static byte[] Load(string file)
        {
            using var image = Cv2.ImRead(file, ImreadModes.Color);
            return Simulation.ToCapture(image);
        }
    }
}
