using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

[Collection(nameof(ReplayDeviceTiming))]
public sealed class ArenaNavigationReplayTests
{
    private const string Frames = "tests/fixtures/evidence/2026-12-20/arena-152/";
    private const string Hall = "084254-022", Home = "084255-733", StaleHome = "084257-432", Black = "084259-132";
    private const string Tournament = "084300-833", Held = "084314-466", Later = "084408-866", Duel = "084743-455";
    private static readonly ScreenPoint Entrance = new(1110, 625), TournamentArrow = new(51, 46), DuelArrow = new(75, 55);

    [LocalArena]
    public async Task DelayedHomeCannotPressTheTournamentCardAndAnAccidentalEntryBacksOutOnce()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var arena = new ArenaRewards(Assets, ocr);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        var home = Capture(Home);
        var stale = Capture(StaleHome);
        Tick(home);
        Tick(home);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal(Entrance, Assert.Single(device.Presses));
        device.Entered.Reset();
        await Task.Delay(800);
        Tick(stale);
        Tick(stale);
        Assert.False(device.Entered.Wait(80));
        Tick(Capture(Black));
        Tick(Capture(Tournament));
        Tick(Capture(Held));
        Assert.True(device.Entered.Wait(500));
        device.Entered.Reset();
        await Task.Delay(800);
        Tick(Capture(Later));
        Assert.False(device.Entered.Wait(80));
        Assert.Equal([Entrance, TournamentArrow], device.Presses.ToArray());
        Assert.False(arena.Completion.IsCompleted);

        void Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            arena.Recognize(stamp, pixels);
            arena.Decide(stamp, touch);
        }
    }

    [LocalArena]
    public async Task AnExpiredEntranceOrALaterTaskHandoffAllowsANewHomePress()
    {
        await using var ocr = new OcrQueue(simulatedDelayMs: 1);
        using var arena = new ArenaRewards(Assets, ocr);
        var device = new MockTouch { ExpireOnce = [Entrance] };
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var home = Capture(StaleHome);
        for (int i = 1; i <= 3; i++)
        {
            Assert.True(touch.TryStamp(i, out var stamp));
            arena.Recognize(stamp, home);
            arena.Decide(stamp, touch);
            if (i == 2)
            {
                await Task.Delay(800);
                Assert.Empty(device.Presses);
            }
        }
        Assert.True(device.Entered.Wait(500));
        Assert.Equal(Entrance, Assert.Single(device.Presses));
        device.Entered.Reset();
        Assert.True(touch.TryStamp(4, out var handoff));
        Assert.True(touch.ChangeScene(handoff));
        await Task.Delay(3100);
        Assert.True(touch.TryStamp(5, out var resumed));
        arena.Recognize(resumed, home);
        arena.Decide(resumed, touch);
        Assert.True(device.Entered.Wait(500));
        Assert.Equal([Entrance, Entrance], device.Presses.ToArray());
        Assert.False(arena.Completion.IsCompleted);
    }

    [LocalArena]
    public async Task NavigationRequiresTheTournamentLayoutAndRechecksBothBackButtonsBeforeReturningHome()
    {
        using var navigation = new TaskMenuNavigation(Assets);
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        var black = Capture(Black);
        Assert.True(Tick(black));
        Assert.True(Tick(black));
        foreach (var area in new[] { new Rect(8, 4, 96, 88), new Rect(110, 15, 136, 68),
            new Rect(260, 28, 40, 42), new Rect(650, 92, 260, 50), new Rect(1053, 172, 162, 38), new Rect(1218, 173, 51, 37) })
        {
            using var image = Load(Later);
            Cv2.Rectangle(image, area, area.X == 1053 ? Scalar.White : Scalar.Black, -1);
            var masked = SimulationReplay.ToCapture(image);
            Assert.True(Tick(masked));
            Assert.True(Tick(masked));
        }
        Assert.True(Tick(Capture(Tournament)));
        Assert.Empty(device.Presses);
        Assert.True(Tick(Capture(Held)));
        Assert.True(device.Entered.Wait(500), navigation.ReturnDiagnostic);
        Assert.Equal(TournamentArrow, Assert.Single(device.Presses));
        device.Entered.Reset();
        await Task.Delay(800);
        Assert.True(Tick(Capture(Later)));
        var duel = Capture(Duel);
        Assert.True(Tick(duel));
        Assert.Single(device.Presses);
        Assert.True(Tick(duel));
        Assert.True(device.Entered.Wait(500), navigation.ReturnDiagnostic);
        Assert.Equal([TournamentArrow, DuelArrow], device.Presses.ToArray());
        await Task.Delay(100);
        Assert.False(Tick(Capture(Home)));

        bool Tick(byte[] pixels)
        {
            Assert.True(touch.TryStamp(++sequence, out var stamp));
            navigation.Recognize(stamp, pixels);
            return navigation.ReturnToHome(stamp, touch);
        }
    }

    [LocalArena]
    public void TheGatheringHallArrowAloneDoesNotIdentifyATournament()
    {
        using var reader = new GameScreenReader(Assets, freeAttempts: true, arena: true);
        using var image = Load(Hall);
        using var rgba = image.CvtColor(ColorConversionCodes.BGR2RGBA);
        reader.ReadUpright(new(1, 1, Qpc.Now), rgba);
        Assert.Null(ArenaRewards.TournamentBack(reader, rgba));
    }

    private static Mat Load(string name) => Cv2.ImRead(Path.Combine(Root!, Frames, name + ".png"));
    private static byte[] Capture(string name)
    {
        using var image = Load(name);
        return SimulationReplay.ToCapture(image);
    }

    private static string Assets => Path.Combine(Root!, "assets");
    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "Ninja3Assistant.slnx"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalArenaAttribute : FactAttribute
    {
        public LocalArenaAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(Assets, "family-war/list-back.png")) ||
                !File.Exists(Path.Combine(Assets, "daily-cleanup/duel-arena-menu.png")) ||
                new[] { Hall, Home, StaleHome, Black, Tournament, Held, Later, Duel }
                    .Any(f => !File.Exists(Path.Combine(root, Frames, f + ".png"))))
                Skip = "需要本地 152 赛事和决斗场实拍、返回模板。";
        }
    }
}
