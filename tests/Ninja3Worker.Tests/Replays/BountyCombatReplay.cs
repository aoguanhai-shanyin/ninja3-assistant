using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static async Task<object> VerifyBountyCombatTransition(string repository, string assets, OcrQueue ocr)
    {
        const string run = "tests/fixtures/runtime/daily-cleanup/runs/20261119-144753-036000-bounty-S/";
        byte[][] fights = Enumerable.Range(35, 3).Select(index => Load(run + $"{index:D4}-battle.png")).ToArray();
        const string resultFile = run + "0038-result-tap.png";
        using var end = Cv2.ImRead(Path.Combine(repository, resultFile));
        using var fight = Cv2.ImRead(Path.Combine(repository, run + "0037-battle.png"));
        byte[] settled = SimulationReplay.ToCapture(end);
        // Preserve the result title and confirmation while retaining the previous frame's rope control.
        Copy(fight, end, new(120, 565, 150, 135));
        byte[] fading = SimulationReplay.ToCapture(end);
        using var invite = Cv2.ImRead(Path.Combine(repository, "tests/fixtures/runtime/daily-cleanup/runs/20261123-100713-874000-house/0004-invite-tap.png"));
        Copy(invite, fight, new(320, 180, 640, 410));
        byte[] interrupted = SimulationReplay.ToCapture(fight);
        var messages = new List<string>();
        using var policy = new DailyBounty(assets, ocr, 'S', null, false, false, invitedMatch: true, status: messages.Add);
        using var global = new PresetConfirmation(ocr, policy, systemAssets: assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        Feed(Load("tests/fixtures/runtime/daily-cleanup/runs/20261119-143120-219100-bounty-S/0056-bounty_room-tap.png"));
        Check(policy.Scene == GameScene.TeamRoom && messages.Any(m => m.Contains("已进入受邀的S级")), "S guest room");
        Feed(fights[0]);
        foreach (byte[] frame in fights)
        {
            Feed(frame);
            Check(policy.Scene == GameScene.Battle, "recorded fight");
        }
        var times = new Timing();
        for (int i = 0; i < 120; i++)
        {
            touch.TryStamp(++sequence, out var stamp);
            long start = Qpc.Now;
            global.Recognize(stamp, fights[i % fights.Length]);
            times.Record(start, Qpc.Now);
            Check(policy.Scene == GameScene.Battle, "steady fight");
        }
        CheckSettlement(settled, "recorded result");
        Feed(fights[2]);
        CheckSettlement(fading, "result with previous rope still visible");
        Feed(fights[2]);
        using var reward = Cv2.ImRead(Path.Combine(repository, run + "0040-reward-tap.png"));
        Copy(end, reward, new(120, 565, 150, 135));
        FrameStamp rewardFrame = Feed(SimulationReplay.ToCapture(reward));
        Check(policy.Scene == GameScene.Reward && !touch.IsCurrent(rewardFrame), "reward with previous rope still visible");
        Feed(fights[2]);
        // The game can deliver an invitation while the previous combat controls are still on the screen.
        await Task.Delay(860);
        FrameStamp invitation = Feed(interrupted);
        Check(policy.Scene == GameScene.TeamInvitation && !touch.IsCurrent(invitation), "invitation revoked battle input");
        Feed(interrupted);
        var until = DateTime.UtcNow.AddSeconds(2);
        while (DateTime.UtcNow < until && !device.Presses.Any(p => p.X is > 340 and < 610 && p.Y is > 475 and < 585))
        {
            Feed(interrupted);
            await Task.Delay(15);
        }
        Check(device.Presses.Any(p => p.X is > 340 and < 610 && p.Y is > 475 and < 585), "invitation rejected");
        Feed(fights[2]);
        FrameStamp preset = Feed(Load("tests/fixtures/evidence/2026-11-23/plan-switch/before.png"));
        Check(!touch.IsCurrent(preset), "preset revoked battle input");
        await touch.Pause();
        return new { verified = true, battle = 3, result = resultFile, residualHud = true, invitation = true,
            preset = true, recognize = times.Snapshot() };

        FrameStamp Feed(byte[] data)
        {
            touch.TryStamp(++sequence, out var stamp);
            global.Recognize(stamp, data);
            global.Decide(stamp, touch);
            return stamp;
        }
        void CheckSettlement(byte[] data, string label)
        {
            var frame = Feed(data);
            Check(policy.Scene == GameScene.Settlement && !touch.IsCurrent(frame), $"{label} revoked combat");
        }
        static void Check(bool valid, string label)
        {
            if (!valid) throw new InvalidOperationException($"Bounty combat replay failed: {label}.");
        }
        byte[] Load(string name)
        {
            using var frame = Cv2.ImRead(Path.Combine(repository, name));
            return SimulationReplay.ToCapture(frame);
        }
        static void Copy(Mat source, Mat target, Rect box)
        {
            using var from = new Mat(source, box);
            using var to = new Mat(target, box);
            from.CopyTo(to);
        }
    }
}
