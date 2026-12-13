using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FixedDailyNavigationTests
{
    private const string Abyss = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-opened-abyss.png";
    private const string AbyssList = "tests/fixtures/evidence/2026-11-27/daily-exploration/194047-abyss152-teams.png";
    private const string Pet = "tests/fixtures/runtime/daily-cleanup/runs/20261122-073457-400800-pet_feed/0009-pet-main-done.png";
    private const string Quiz = "tests/fixtures/evidence/2026-12-07/quiz-152-live/after-10.png";
    private const string Home = "tests/fixtures/evidence/2026-12-09/bounty-invite-152/lobby-1.png";
    private const string Rank = "tests/fixtures/evidence/2026-12-09/rank-exit-152/live-101329.png";
    private const string Invitation = "tests/fixtures/evidence/2026-12-01/bounty-invitation/rank-invite.png";
    private const string Loading = "tests/fixtures/evidence/2026-12-06/family-boss-152-live/152-loading.png";

    [LocalReplay]
    public async Task HeldOutActivityPagesReturnUsingImagesWithoutSubmittingOcr()
    {
        using var home = Load(Home);
        foreach (var (path, scene) in new[]
        {
            (Abyss, GameScene.AbyssAdventure), (Pet, GameScene.PetPatrol), (Quiz, GameScene.LandladyQuiz)
        })
        {
            await using var ocr = new OcrQueue(simulatedDelayMs: 30);
            using var nav = new TaskMenuNavigation(Assets, ocr);
            var device = new MockTouch();
            using var touch = new TouchLoop(device);
            await touch.Initialized;
            using var screen = Load(path);
            byte[] capture = SimulationReplay.ToCapture(screen);
            Assert.True(Tick(capture, 1));
            Assert.StartsWith($"页面={scene}，可验证退出=有", nav.EntryDiagnostic);
            Assert.Equal(0, device.DownCount); // New scene invalidates prior input plans.
            Assert.True(Tick(capture, 2));
            Assert.True(device.Entered.Wait(500), nav.ReturnDiagnostic);
            Assert.InRange(device.LastPoint.X, 45, 80);
            Assert.InRange(device.LastPoint.Y, 35, 70);
            Assert.False(Tick(SimulationReplay.ToCapture(home), 3));
            Assert.Equal("已确认到达", nav.ReturnDiagnostic);
            Assert.Equal(0, ocr.Submissions);

            bool Tick(byte[] pixels, long seq)
            {
                Assert.True(touch.TryStamp(seq, out var frame));
                nav.Recognize(frame, pixels);
                return nav.ReturnToHome(frame, touch);
            }
        }
    }

    [LocalReplay]
    public void FixedPageReaderRejectsSimilarPagesAndPartialEvidence()
    {
        using var reader = new GameScreenReader(Assets, navigation: true);
        foreach (string path in new[] { AbyssList, Home, Rank, Invitation, Loading })
        {
            using var image = Load(path);
            Assert.False(IsNewPage(Read(image)), path);
        }

        foreach (string path in new[] { Abyss, Pet, Quiz })
        {
            using var image = Load(path);
            Assert.True(IsNewPage(Read(image)), path);
            using var dimmed = new Mat();
            image.ConvertTo(dimmed, image.Type(), alpha: .45);
            Assert.False(IsNewPage(Read(dimmed)), path);
            using var noTitle = image.Clone();
            Cv2.Rectangle(noTitle, new Rect(101, 0, 335, 93), Scalar.Black, -1);
            Assert.False(IsNewPage(Read(noTitle)), path);
            Cv2.Rectangle(image, new Rect(9, 0, 89, 94), Scalar.Black, -1);
            Assert.False(IsNewPage(Read(image)), path);
        }

        GameScreen? Read(Mat bgr)
        {
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            reader.PrepareUprightGray(rgba);
            return reader.ReadFixedActivityExit(new FrameStamp(1, 1, Qpc.Now));
        }
        static bool IsNewPage(GameScreen? result) =>
            result?.Scene is GameScene.AbyssAdventure or GameScene.PetPatrol or GameScene.LandladyQuiz;
    }

    private static Mat Load(string relative) => Cv2.ImRead(Path.Combine(Repository!.FullName, relative));
    private static string Assets => Environment.GetEnvironmentVariable("NINJA3_NAV_REPLAY_ASSETS")
        ?? Path.Combine(Repository!.FullName, "assets");

    private static DirectoryInfo? Repository
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir;
            return null;
        }
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Repository is not { } repo ||
                new[] { Abyss, AbyssList, Pet, Quiz, Home, Rank, Invitation, Loading }
                    .Any(relative => !File.Exists(Path.Combine(repo.FullName, relative))) ||
                !File.Exists(Path.Combine(Assets, "daily-cleanup/nav-abyss-title.png")))
                Skip = "需要本地实拍和候选资源。";
        }
    }
}
