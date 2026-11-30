using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class RegionalBossPolicyReplay
{
    private static readonly Rect JoinButton = new(390, 545, 200, 65);

    public static async Task<object> Verify(string repository, string assets)
    {
        const string chatFile = "tests/fixtures/experiments/2026-11-27/regional-boss/user-card-full.png";
        const string roomFile = "tests/fixtures/runtime/daily-cleanup/runs/20261119-143120-219100-bounty-S/0056-bounty_room-tap.png";
        const string fights = "tests/fixtures/runtime/daily-cleanup/runs/20261119-144753-036000-bounty-S/";
        const string resultFile = fights + "0038-result-tap.png";
        const string defeatFile = "tests/fixtures/evidence/2026-11-23/instance-login/bounty-friend-defeat.png";
        const string leaveFile = "tests/fixtures/evidence/2026-11-16/daily-exploration/134425-bounty-leave-room.png";
        const string homeFile = "tests/fixtures/evidence/2026-11-23/instance-login/instance1-isolated-175003.png";
        string evidence = Path.Combine(repository, "data/experiments/2026-11-27/regional-boss/policy-fixtures");
        Directory.CreateDirectory(evidence);
        using var result = Read(resultFile);
        using var banner = Cv2.ImRead(Path.Combine(assets, "hayabusa-victory.png"), ImreadModes.Color);
        if (banner.Empty()) throw new InvalidDataException("Missing common victory banner for the derived test fixture.");
        using var victory = result.Clone();
        using (var target = new Mat(victory, new Rect(400, 300, banner.Width, banner.Height))) banner.CopyTo(target);
        using var settlement = result.Clone();
        Cv2.Rectangle(settlement, new Rect(300, 180, 800, 400), Scalar.Black, -1);
        Cv2.ImWrite(Path.Combine(evidence, "victory-derived.png"), victory);
        Cv2.ImWrite(Path.Combine(evidence, "settlement-derived.png"), settlement);
        byte[] chat = Capture(chatFile), room = Capture(roomFile), failure = Capture(defeatFile),
            leave = Capture(leaveFile), home = Capture(homeFile), win = Simulation.ToCapture(victory),
            settled = Simulation.ToCapture(settlement);
        byte[][] battle = Enumerable.Range(35, 3).Select(index => Capture(fights + $"{index:D4}-battle.png")).ToArray();
        var directory = Directory.CreateTempSubdirectory("ninja3-regional-policy-");
        await using var ocr = new OcrQueue(assets);
        List<object> checks = [];
        try
        {
            using (var replay = NewCase(1))
            {
                await JoinAndReady(replay);
                await Fight(replay);
                await replay.Until(win, () => replay.Progress.ReadRegionalBossWins(Today()) == 1, "successful settlement");
                await replay.Hold(win, 1400);
                await replay.Hold(settled, 1400);
                Check(replay.Progress.ReadRegionalBossWins(Today()) == 1 &&
                    new DailyProgress(directory.FullName, 1, directory.FullName).ReadRegionalBossWins(Today()) == 1,
                    "Repeated victory/settlement frames or a new progress reader duplicated the win.");
                replay.Policy.ReturnToHome();
                await ReturnHome(replay);
                checks.Add(replay.Proof("joined-fought-success-once", 1));
            }
            using (var replay = NewCase(2))
            {
                await JoinAndReady(replay);
                await replay.Hold(win, 1700);
                Check(replay.Policy.Scene == GameScene.Settlement && replay.Joined &&
                    replay.Progress.ReadRegionalBossWins(Today()) == 0 && !replay.SawFight,
                    "Joining a room without observing battle was counted as a victory.");
                checks.Add(replay.Proof("joined-without-fight", 0));
            }
            using (var replay = NewCase(3))
            {
                await replay.Hold(battle[0], 150);
                await replay.Hold(win, 1200);
                Check(replay.Policy.Scene == GameScene.Settlement && !replay.Joined &&
                    replay.Progress.ReadRegionalBossWins(Today()) == 0 && !replay.SawFight,
                    "A battle without a regional recruitment join was counted.");
                checks.Add(replay.Proof("battle-without-join", 0));
            }
            using (var replay = NewCase(4))
            {
                await JoinAndReady(replay);
                await Fight(replay);
                int released = replay.Device.UpCount;
                await replay.Until(failure, () => replay.Policy.Scene == GameScene.BountyDefeat &&
                    replay.Device.UpCount > released && replay.Device.LastPoint == new ScreenPoint(638, 545), "defeat confirmation");
                await replay.Hold(settled, 150);
                Check(replay.Progress.ReadRegionalBossWins(Today()) == 0, "A defeat or its following settlement counted as success.");
                checks.Add(replay.Proof("defeat-not-counted", 0));
            }
            using (var replay = NewCase(5))
            {
                await replay.Hold(win, 150);
                await replay.Hold(settled, 150);
                Check(replay.Policy.Scene == GameScene.Settlement && replay.Progress.ReadRegionalBossWins(Today()) == 0,
                    "Starting on an old successful settlement counted a new win.");
                checks.Add(replay.Proof("startup-old-settlement", 0));
            }
            using (var replay = NewCase(6))
            {
                for (int index = 0; index < DailyProgress.RegionalBossDailyLimit; index++)
                    replay.Progress.ConfirmRegionalBossWin(Today(), $"existing-{index}");
                await replay.Hold(chat, 200);
                Check(!replay.Device.Presses.Any(point => JoinButton.Contains(new Point(point.X, point.Y))),
                    "A regional team was joined after ten successful settlements.");
                await replay.Until(home, () => replay.Policy.Completion.IsCompletedSuccessfully, "quota completion at home");
                checks.Add(replay.Proof("ten-wins-no-more-joins", 10));
            }
            using (var replay = NewCase(7))
            {
                await JoinAndReady(replay);
                replay.Advance(58_000);
                await replay.Hold(room, 200);
                Check(!replay.Device.Presses.Contains(new ScreenPoint(65, 50)), "Guest left before the room deadline.");
                replay.Advance(2000);
                int released = replay.Device.UpCount;
                await replay.Until(room, () => replay.Device.UpCount > released && replay.Device.LastPoint == new ScreenPoint(65, 50),
                    "guest leaves when the captain has not started within 60 seconds");
                await replay.Until(leave, () => replay.Device.LastPoint == new ScreenPoint(810, 525), "guest confirms timed-out exit");
                Check(!replay.SawFight && replay.Progress.ReadRegionalBossWins(Today()) == 0, "A room timeout counted as a match.");
                checks.Add(replay.Proof("unstarted-room-times-out", 0));
            }
            return new { verified = true, synthetic = true, gameInput = "MockTouch only", checks,
                fixtureScope = "Real OCR on the preserved user recruitment card; borrowed common bounty room, battle, defeat and exit frames. " +
                    "The two success/settlement test images are derived from a bounty result with the common victory banner. " +
                    "This verifies production policy transitions, not a live regional-boss match or its unrecorded room/result layout.",
                sources = new { chatFile, roomFile, battle = fights + "0035–0037-battle.png", resultFile, defeatFile, leaveFile, homeFile },
                derivedFixtures = evidence };
        }
        finally { directory.Delete(recursive: true); }

        DateOnly Today() => DailyProgress.GameDay(DateTimeOffset.UtcNow);
        ReplayCase NewCase(int index) => new(assets, ocr, new DailyProgress(directory.FullName, index, directory.FullName));
        async Task JoinAndReady(ReplayCase replay)
        {
            await replay.Until(chat, () => replay.Joined && replay.Device.Presses.Any(point =>
                JoinButton.Contains(new Point(point.X, point.Y))) && replay.Device.UpCount > 0, "real OCR recruitment join");
            int released = replay.Device.UpCount;
            await replay.Until(room, () => replay.Policy.Scene == GameScene.TeamRoom && replay.Device.UpCount > released,
                "borrowed team room ready");
        }
        async Task Fight(ReplayCase replay)
        {
            for (int index = 0; index < 3; index++) await replay.Hold(battle[index], 50);
            Check(replay.SawFight && replay.Policy.Scene == GameScene.Battle, "The joined-to-battle chain was not observed.");
        }
        async Task ReturnHome(ReplayCase replay)
        {
            int released = replay.Device.UpCount;
            await replay.Until(room, () => replay.Device.UpCount > released && replay.Device.LastPoint == new ScreenPoint(65, 50),
                "leave borrowed team room");
            released = replay.Device.UpCount;
            await replay.Until(leave, () => replay.Device.UpCount > released && replay.Device.LastPoint == new ScreenPoint(810, 525),
                "confirm leaving team");
            await replay.Until(home, () => replay.Policy.Parked, "park at home");
        }
        Mat Read(string relative)
        {
            var image = Cv2.ImRead(Path.Combine(repository, relative), ImreadModes.Color);
            if (!image.Empty() && image.Size() == new Size(1280, 720)) return image;
            image.Dispose();
            throw new InvalidDataException($"Regional boss replay requires the archived 1280×720 fixture: {relative}");
        }
        byte[] Capture(string relative) { using var image = Read(relative); return Simulation.ToCapture(image); }
    }

    private sealed class ReplayCase : IDisposable
    {
        private long sequence;
        private long offset;
        private readonly List<string> status = [];
        public readonly MockTouch Device = new();
        public readonly TouchLoop Touch;
        public readonly RegionalBoss Policy;
        public readonly DailyProgress Progress;
        public bool Joined => status.Any(message => message.StartsWith("已点击地区首领队伍", StringComparison.Ordinal));
        public bool SawFight => status.Any(message => message.StartsWith("地区首领已入战", StringComparison.Ordinal));

        public ReplayCase(string assets, OcrQueue ocr, DailyProgress progress)
        {
            Progress = progress;
            Touch = new(Device);
            Policy = new(assets, ocr, progress, status: status.Add, clock: () => Qpc.Now + offset);
        }

        public void Advance(int milliseconds) => offset += Qpc.Milliseconds(milliseconds);

        public async Task Until(byte[] pixels, Func<bool> done, string label, int timeout = 6000)
        {
            await Touch.Initialized;
            var watch = Stopwatch.StartNew();
            do
            {
                if (!Touch.TryStamp(++sequence, out var frame)) throw new InvalidOperationException("Mock input refused a frame stamp.");
                Policy.Recognize(frame, pixels);
                Policy.Decide(frame, Touch);
                if (Touch.Fault is { } error) throw new InvalidOperationException("Mock regional boss input failed.", error);
                if (done()) return;
                await Task.Delay(20);
            } while (watch.ElapsedMilliseconds < timeout);
            throw new InvalidOperationException($"Regional boss policy replay: {label}; scene={Policy.Scene}; " +
                $"presses={string.Join(',', Device.Presses)}; status={string.Join('|', status)}");
        }

        public async Task Hold(byte[] pixels, int milliseconds)
        {
            var watch = Stopwatch.StartNew();
            await Until(pixels, () => watch.ElapsedMilliseconds >= milliseconds, "repeat unchanged frame", milliseconds + 2000);
        }

        public object Proof(string name, int wins) => new { name, wins, joined = Joined, fought = SawFight,
            presses = Device.DownCount, releases = Device.UpCount, status = status.ToArray() };

        public void Dispose() { Touch.Dispose(); Policy.Dispose(); }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
