using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class RegionalBossPolicyReplay
{
    private static readonly Rect JoinButton = new(409, 533, 187, 50);
    private const string ChatFile = "tests/fixtures/experiments/2026-11-30/regional-boss-missed/live-card.png";

    public static async Task<object> VerifySettlement(string repository, string assets)
    {
        const string fixtures = "tests/fixtures/evidence/2026-12-01/regional-settlement/";
        byte[] chat = Capture(ChatFile), defeat = Capture(fixtures + "defeat.png"),
            victory = Capture(fixtures + "bounty-victory.png");
        // This native family-war frame uses the same reward splash and button as the regional preview.
        byte[] reward = Capture("tests/fixtures/experiments/2026-11-29/family-war-live/152-20-53-47-346.png");
        byte[] room = Compose(("ready", new(1100, 655)));
        byte[] battle = Compose(("battle-slide", new(160, 630)), ("battle-jump", new(1100, 630)));
        var directory = Directory.CreateTempSubdirectory("ninja3-regional-settlement-");
        try
        {
            await using var ocr = new OcrQueue(assets);
            var memory = new BountySquadMemory { Squad = 2 };
            using var other = new BountySquadSelection(1, ocr, memory: memory);
            other.Begin();
            Check(other.Active && !other.Confirmed, "A different target did not start squad selection.");
            other.Reset();
            Check(memory.Squad == 2, "A cancelled squad preview forgot the equipped squad.");
            var progress = new DailyProgress(directory.FullName, 1, directory.FullName);
            using var replay = new ReplayCase(assets, progress);
            var today = DailyProgress.GameDay(DateTimeOffset.UtcNow);
            await Round();
            Check(replay.Policy.BattleOwnsFrames, "The joined regional battle did not take recognition ownership.");
            byte[] blank = Compose();
            await replay.Until(blank, () => replay.Policy.CaptureMode == CaptureContext.Combat,
                "brief HUD loss keeps combat capture mode");
            Check(replay.Policy.BattleOwnsFrames, "A single missing HUD handed control back to navigation.");
            replay.Advance(150);
            await replay.Until(blank, () => !replay.Policy.BattleOwnsFrames, "persistent HUD loss returns to navigation");
            await replay.Until(battle, () => replay.Policy.BattleOwnsFrames, "a fresh battle HUD retakes ownership");
            await replay.Until(defeat, () => replay.Policy.Scene == GameScene.BountyDefeat &&
                replay.Device.LastPoint == new ScreenPoint(638, 545), "real regional defeat: confirm");
            Check(!replay.Policy.BattleOwnsFrames && progress.ReadRegionalBossWins(today) == 0,
                "Defeat did not return ownership or was counted as a win.");
            replay.Advance(1200);
            await ConfirmReward(replay, "dismiss a reward after defeat without counting a win");
            Check(progress.ReadRegionalBossWins(today) == 0, "A reward after defeat counted as a win.");
            replay.Advance(1200);
            await Round();
            await replay.Until(victory, () => replay.Device.LastPoint == new ScreenPoint(649, 677),
                "shared bounty victory: confirm");
            await replay.Hold(victory, 1300);
            Check(progress.ReadRegionalBossWins(today) == 1, "Shared victory was not counted exactly once.");
            replay.Advance(1200);
            await ConfirmReward(replay, "dismiss a reward after a recorded victory");
            Check(progress.ReadRegionalBossWins(today) == 1, "A reward after victory counted it again.");
            Check(replay.Device.Presses.Count(point => point == new ScreenPoint(1100, 655)) == 2 &&
                !replay.Device.Presses.Contains(new ScreenPoint(1210, 450)),
                "Returning directly to chat did not resume recruitment and ready without opening deployment.");

            using var fresh = new ReplayCase(assets, progress);
            using var navigation = new TaskMenuNavigation(assets);
            await fresh.Until(defeat, () => fresh.Device.LastPoint == new ScreenPoint(638, 545),
                "retry navigation recovers a stale defeat", navigation: navigation);
            await fresh.Until(victory, () => fresh.Device.LastPoint == new ScreenPoint(649, 677),
                "old victory is dismissed without recording a win");
            fresh.Advance(1200);
            await ConfirmReward(fresh, "dismiss an old reward without recording a win");
            Check(progress.ReadRegionalBossWins(today) == 1, "An old victory or reward was counted by a restarted policy.");
            await fresh.Until(reward, () => fresh.Device.LastPoint == new ScreenPoint(640, 644) &&
                fresh.Device.Presses.Count(point => point == new ScreenPoint(640, 644)) >= 2,
                "retry navigation recovers a stale reward", navigation: navigation);

            replay.Advance(1200);
            await Round();
            byte[] buttonOnly = Compose(("daily-cleanup/mail-confirm", new(640, 644)));
            await replay.Hold(buttonOnly, 300);
            Check(progress.ReadRegionalBossWins(today) == 1 && replay.Device.LastPoint != new ScreenPoint(640, 644),
                "A confirm button without the reward splash was treated as success.");
            await ConfirmReward(replay, "confirm a direct post-battle reward without a victory banner");
            await replay.Hold(reward, 1300);
            Check(!replay.Policy.BattleOwnsFrames && progress.ReadRegionalBossWins(today) == 2,
                "The direct reward did not return battle ownership or was not counted exactly once.");
            replay.Advance(1200);
            await Round();
            return new { verified = true, realRegionalDefeat = true, sharedBountyVictory = true,
                directReward = true, staleRewardNotCounted = true, rewardAfterDefeatNotCounted = true,
                resumedRecruitment = true, retryNavigation = true, battleHandoff = true, temporaryHudLoss = true,
                rememberedSquad = memory.Squad, newWins = 2,
                gameInput = "MockTouch only; reward uses a native family-war frame with the same popup layout" };

            async Task Round()
            {
                int presses = replay.Device.Presses.Count(point => JoinButton.Contains(new Point(point.X, point.Y)));
                await replay.Until(chat, () => replay.Device.Presses.Count(point =>
                    JoinButton.Contains(new Point(point.X, point.Y))) > presses, "join a regional recruitment");
                await replay.Until(room, () => replay.Device.LastPoint == new ScreenPoint(1100, 655),
                    "ready without opening deployment");
                await replay.Until(battle, () => replay.Policy.Scene == GameScene.Battle && replay.SawFight, "enter battle");
            }
        }
        finally { directory.Delete(recursive: true); }

        async Task ConfirmReward(ReplayCase replay, string label)
        {
            var button = new ScreenPoint(640, 644);
            int count = replay.Device.Presses.Count(point => point == button);
            await replay.Until(reward, () => replay.Device.Presses.Count(point => point == button) > count, label);
        }

        byte[] Capture(string file)
        {
            using var image = Cv2.ImRead(Path.Combine(repository, file), ImreadModes.Color);
            Check(!image.Empty() && image.Size() == new Size(1280, 720), $"Missing archived frame: {file}");
            return SimulationReplay.ToCapture(image);
        }
        byte[] Compose(params (string Name, ScreenPoint Center)[] templates)
        {
            using var image = new Mat(720, 1280, MatType.CV_8UC3, Scalar.Black);
            foreach (var (name, center) in templates)
            {
                using var template = Cv2.ImRead(Path.Combine(assets, name + ".png"), ImreadModes.Color);
                using var target = new Mat(image, new Rect(center.X - template.Width / 2,
                    center.Y - template.Height / 2, template.Width, template.Height));
                template.CopyTo(target);
            }
            return SimulationReplay.ToCapture(image);
        }
    }

    public static async Task<object> Verify(string repository, string assets)
    {
        const string chatFile = ChatFile;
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
            leave = Capture(leaveFile), home = Capture(homeFile), win = SimulationReplay.ToCapture(victory),
            settled = SimulationReplay.ToCapture(settlement);
        byte[][] battle = Enumerable.Range(35, 3).Select(index => Capture(fights + $"{index:D4}-battle.png")).ToArray();
        var directory = Directory.CreateTempSubdirectory("ninja3-regional-policy-");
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
                fixtureScope = "Native regional recruitment frame; borrowed common bounty room, battle, defeat and exit frames. " +
                    "The two success/settlement test images are derived from a bounty result with the common victory banner. " +
                    "This verifies production policy transitions, not a live regional-boss match or its unrecorded room/result layout.",
                sources = new { chatFile, roomFile, battle = fights + "0035–0037-battle.png", resultFile, defeatFile, leaveFile, homeFile },
                derivedFixtures = evidence };
        }
        finally { directory.Delete(recursive: true); }

        DateOnly Today() => DailyProgress.GameDay(DateTimeOffset.UtcNow);
        ReplayCase NewCase(int index) => new(assets, new DailyProgress(directory.FullName, index, directory.FullName));
        async Task JoinAndReady(ReplayCase replay)
        {
            await replay.Until(chat, () => replay.Joined && replay.Device.Presses.Any(point =>
                JoinButton.Contains(new Point(point.X, point.Y))) && replay.Device.UpCount > 0, "native recruitment join");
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
        byte[] Capture(string relative) { using var image = Read(relative); return SimulationReplay.ToCapture(image); }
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

        public ReplayCase(string assets, DailyProgress progress)
        {
            Progress = progress;
            Touch = new(Device);
            Policy = new(assets, progress, status: status.Add, clock: () => Qpc.Now + offset);
        }

        public void Advance(int milliseconds) => offset += Qpc.Milliseconds(milliseconds);

        public async Task Until(byte[] pixels, Func<bool> done, string label, int timeout = 6000,
            TaskMenuNavigation? navigation = null)
        {
            await Touch.Initialized;
            var watch = Stopwatch.StartNew();
            do
            {
                if (!Touch.TryStamp(++sequence, out var frame)) throw new InvalidOperationException("Mock input refused a frame stamp.");
                if (navigation is null)
                {
                    Policy.Recognize(frame, pixels);
                    Policy.Decide(frame, Touch);
                }
                else
                {
                    navigation.Recognize(frame, pixels);
                    navigation.ReturnToHome(frame, Touch, TaskMenuDestination.RegionalBoss);
                }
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
