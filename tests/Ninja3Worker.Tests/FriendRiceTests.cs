using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class FriendRiceTests
{
    private static readonly DirectoryInfo? Repository = FindRepository();
    private const string Evidence = "tests/fixtures/evidence/2026-12-10/friend-rice-185";

    [LocalReplay]
    public void WinterHomeRecognizesFriendsWithoutGuessingOnOtherPages()
    {
        using var reader = new GameScreenReader(Path.Combine(Repository!.FullName, "assets"), friends: true);
        using var home = Load("home");
        using var rank = Load("paused");
        using var friends = Load("friends");
        using var inbox = Load("inbox");
        GameScreen Check(Mat image) => reader.ReadBgr(new(1, 1, Qpc.Now), image);

        var entry = Check(home);
        Assert.Equal(GameScene.Home, entry.Scene);
        var point = Assert.IsType<ScreenPoint>(entry.Find(GameControl.OpenFriends));
        Assert.InRange(point.X, 32, 72);
        Assert.InRange(point.Y, 335, 403);
        foreach (var image in new[] { rank, friends, inbox })
            Assert.Null(Check(image).Find(GameControl.OpenFriends));

        using var covered = new Mat(home, new Rect(10, 320, 84, 98));
        covered.SetTo(Scalar.Black);
        Assert.Null(Check(home).Find(GameControl.OpenFriends));
    }

    [LocalReplay]
    public async Task FullInboxAndExhaustedGiftAllowanceFinishAtOneFps()
    {
        string assets = Path.Combine(Repository!.FullName, "assets");
        string[] sequence = ["home", "friends", "inbox", "friends-return"];
        byte[][] frames = sequence.Select(name =>
        {
            using var image = Load(name);
            return SimulationReplay.ToCapture(image);
        }).ToArray();
        ReplayStep[] steps =
        [
            new("open friends", 52, 365),
            new("open inbox", 1217, 49),
            new("close inbox", 640, 700),
            new("return to friends without sending any gifts")
        ];
        var device = new ReplayDevice(steps, frames);
        var day = DailyProgress.GameDay(DateTimeOffset.Now);
        var directory = Directory.CreateTempSubdirectory("Ninja3Friend185-");
        try
        {
            var progress = new DailyProgress(directory.FullName, 1, directory.FullName);
            Assert.True(progress.ReserveRiceGifts(day, 15));
            await using var ocr = new OcrQueue(assets);
            using var activity = new FriendRice(assets, ocr, progress, day);
            using var touch = new TouchLoop(device);
            using var loop = new FrameLoop(device, activity, touch, new(1, 20, 10));
            await activity.Completion.WaitAsync(TimeSpan.FromSeconds(15));
            await touch.Pause();
            Assert.Null(loop.Fault ?? touch.Fault);
            Assert.Equal(3, device.Index);
            Assert.Equal(0, progress.RemainingRiceGifts(day));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Repository!.FullName, Evidence, name + ".png"));

    private static DirectoryInfo? FindRepository()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj")))
                return dir;
        return null;
    }

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            if (Repository is null ||
                !File.Exists(Path.Combine(Repository.FullName, "assets/daily-cleanup/friend-home.png")) ||
                new[] { "home", "friends", "inbox", "friends-return", "paused" }.Any(name =>
                    !File.Exists(Path.Combine(Repository.FullName, Evidence, name + ".png"))))
                Skip = "Requires the local 185 game replay and visual assets.";
        }
    }
}
