using System.Diagnostics;
using System.Runtime.InteropServices;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class RegionalBossListeningReplay
{
    private static readonly Rect RegionTab = new(550, 8, 183, 61);
    private static readonly Rect JoinButton = new(409, 533, 187, 50);

    public static async Task<object> Verify(string repository, string assets)
    {
        const string expiredFile = "tests/fixtures/experiments/2026-11-27/regional-boss/current-screen.png";
        const string familyFile = "tests/fixtures/experiments/2026-11-27/regional-boss-listening/current.png";
        const string availableFile = "tests/fixtures/experiments/2026-11-30/regional-boss-missed/live-card.png";
        using var expired = Read(expiredFile);
        using var family = Read(familyFile);
        using var available = Read(availableFile);
        using var empty = expired.Clone();
        Vec3b background = empty.At<Vec3b>(100, 3);
        Cv2.Rectangle(empty, new Rect(12, 70, 721, 575),
            new Scalar(background.Item0, background.Item1, background.Item2), -1);
        string emptyFile = Path.Combine(repository, "data/experiments/2026-11-27/regional-boss-listening/empty-chat-derived.png");
        Directory.CreateDirectory(Path.GetDirectoryName(emptyFile)!);
        Cv2.ImWrite(emptyFile, empty);
        object fixtures;
        using (var engine = await OnnxOcr.Open(assets))
        {
            var old = Parse(expired);
            var otherChannel = Parse(family);
            var absent = Parse(empty);
            Check(old.Reading.RegionSelected && old.Reading.Join is null &&
                old.Text.Contains("超时失效", StringComparison.Ordinal), "The real old card was not recognized as expired regional chat.");
            Check(otherChannel.Reading.RegionTab is not null && !otherChannel.Reading.RegionSelected &&
                otherChannel.Reading.Join is null, "The real selected family channel was mistaken for regional recruitment.");
            Check(absent.Reading.RegionSelected && absent.Reading.Join is null,
                "The derived empty channel lost its selected region or acquired a recruitment card.");
            fixtures = new { expired = new { old.Text, old.Reading },
                family = new { otherChannel.Text, otherChannel.Reading }, empty = new { absent.Text, absent.Reading } };

            (string Text, RegionalBossChat.Reading Reading) Parse(Mat bgr)
            {
                using var bgra = new Mat();
                using var patch = new Mat(bgr, RegionalBossChat.Area);
                using var input = new Mat();
                Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
                Cv2.CvtColor(patch, input, ColorConversionCodes.BGR2BGRA);
                Check(RegionalBossChat.Visible(bgra), "A listening fixture did not contain a recognized chat panel.");
                byte[] pixels = new byte[input.Width * input.Height * 4];
                Marshal.Copy(input.Data, pixels, 0, pixels.Length);
                var result = engine.Recognize(pixels, input.Width, input.Height);
                return (result.Text, RegionalBossChat.Read(result.Words, bgra, bgra));
            }
        }

        byte[] expiredPixels = Simulation.ToCapture(expired), familyPixels = Simulation.ToCapture(family),
            emptyPixels = Simulation.ToCapture(empty), availablePixels = Simulation.ToCapture(available);
        await VerifyNavigation();
        var directory = Directory.CreateTempSubdirectory("ninja3-regional-listening-");
        try
        {
            var progress = new DailyProgress(directory.FullName, 1, directory.FullName);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            await using var ocr = new OcrQueue(assets);
            List<string> status = [];
            long offset = 0, sequence = 0;
            using var policy = new RegionalBoss(assets, ocr, progress, status: status.Add, clock: () => Qpc.Now + offset);
            await Until(familyPixels, () => device.Presses.Any(InRegionTab) && device.UpCount > 0,
                "switch the real family channel to the regional tab");
            Check(device.Presses.All(InRegionTab), "The family channel caused a join or a close instead of selecting the regional tab.");
            int regionPresses = device.DownCount;
            await Hold(expiredPixels, 1500);
            for (int index = 0; index < 4; index++)
            {
                offset += Qpc.Milliseconds(30_000);
                await Hold(expiredPixels, 60);
                CheckListening("expired recruitment after the virtual wait");
            }
            await Hold(emptyPixels, 1200);
            offset += Qpc.Milliseconds(60_000);
            await Hold(emptyPixels, 60);
            CheckListening("empty regional message list");
            var appeared = Stopwatch.StartNew();
            await Until(availablePixels, () => device.Presses.Any(InJoinButton) && device.UpCount > regionPresses &&
                status.Any(message => message.StartsWith("已点击地区首领队伍", StringComparison.Ordinal)),
                "join a newly appeared real recruitment card");
            Check(!policy.Completion.IsCompleted && !policy.Parked &&
                progress.ReadRegionalBossWins(DailyProgress.GameDay(DateTimeOffset.UtcNow)) == 0 &&
                device.Presses.All(point => InRegionTab(point) || InJoinButton(point)) &&
                device.Presses.Count(InJoinButton) == 1,
                "Listening closed chat, completed, counted a win, or joined more than once.");
            return new { verified = true, gameInput = "MockTouch only", virtualIdleSeconds = 180,
                expiredCardNotClicked = true, emptyListKeptListening = true, familyChannelSelectedRegion = true,
                dynamicRecruitmentJoined = true, newCardToJoinMs = appeared.ElapsedMilliseconds,
                wins = 0, presses = device.Presses.ToArray(), status = status.ToArray(), fixtures,
                navigation = new { regionalChatHandedToPolicy = true, normalHomeClosedChat = true },
                sources = new { expiredFile, familyFile, availableFile },
                derived = new { image = emptyFile, synthetic = true, description = "Only the message list was erased; real chat tabs and panel pixels remain." } };

            void CheckListening(string label) => Check(!policy.Completion.IsCompleted && !policy.Parked &&
                device.DownCount == regionPresses &&
                progress.ReadRegionalBossWins(DailyProgress.GameDay(DateTimeOffset.UtcNow)) == 0,
                $"Regional listening exited, clicked an old card, or changed progress: {label}.");
            async Task Hold(byte[] pixels, int milliseconds)
            {
                var watch = Stopwatch.StartNew();
                await Until(pixels, () => watch.ElapsedMilliseconds >= milliseconds, "repeat idle chat", milliseconds + 2000);
            }
            async Task Until(byte[] pixels, Func<bool> done, string label, int timeout = 6000)
            {
                var watch = Stopwatch.StartNew();
                do
                {
                    Check(touch.TryStamp(++sequence, out var frame), "Mock input refused a listening frame.");
                    policy.Recognize(frame, pixels);
                    policy.Decide(frame, touch);
                    if (touch.Fault is { } error) throw new InvalidOperationException("Listening mock input failed.", error);
                    if (done()) return;
                    await Task.Delay(20);
                } while (watch.ElapsedMilliseconds < timeout);
                throw new InvalidOperationException($"Regional listening replay: {label}; presses={string.Join(',', device.Presses)}; " +
                    $"status={string.Join('|', status)}");
            }
        }
        finally { directory.Delete(recursive: true); }

        async Task VerifyNavigation()
        {
            using var navigation = new TaskMenuNavigation(assets);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            long sequence = 0;
            foreach (byte[] pixels in new[] { familyPixels, expiredPixels })
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock input refused a navigation frame.");
                navigation.Recognize(frame, pixels);
                Check(navigation.HasEnteredGame && !navigation.ReturnToHome(frame, touch, TaskMenuDestination.RegionalBoss),
                    "Regional navigation tried to close an already open real chat panel.");
            }
            await Task.Delay(100);
            Check(device.DownCount == 0, "Regional navigation clicked before handing chat to its policy.");
            var watch = Stopwatch.StartNew();
            do
            {
                Check(touch.TryStamp(++sequence, out var frame), "Mock input refused a home-navigation frame.");
                navigation.Recognize(frame, expiredPixels);
                Check(navigation.ReturnToHome(frame, touch, TaskMenuDestination.Home),
                    "Normal home navigation incorrectly treated an open chat panel as home.");
                if (device.UpCount > 0) break;
                await Task.Delay(20);
            } while (watch.ElapsedMilliseconds < 2000);
            Check(device.UpCount > 0 && device.Presses.All(point => point == new ScreenPoint(1210, 450)),
                "Normal home navigation did not close chat with its existing background control.");
            if (touch.Fault is { } error) throw new InvalidOperationException("Navigation mock input failed.", error);
        }
        Mat Read(string relative)
        {
            var image = Cv2.ImRead(Path.Combine(repository, relative), ImreadModes.Color);
            if (!image.Empty() && image.Size() == new Size(1280, 720)) return image;
            image.Dispose();
            throw new InvalidDataException($"Regional listening replay needs its archived 1280×720 image: {relative}");
        }
    }

    private static bool InRegionTab(ScreenPoint point) => RegionTab.Contains(new Point(point.X, point.Y));
    private static bool InJoinButton(ScreenPoint point) => JoinButton.Contains(new Point(point.X, point.Y));
    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
