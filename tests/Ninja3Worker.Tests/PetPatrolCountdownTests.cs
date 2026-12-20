using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class PetPatrolCountdownTests
{
    private const string Folder = "tests/fixtures/evidence/2026-12-19/family-war-152";

    [Theory]
    [InlineData("01小时32分", 5520)]
    [InlineData("01小时40秒", 3640)]
    [InlineData("01小时42秒", 3642)]
    [InlineData("07小时59秒", 25259)]
    [InlineData("8小时", 28800)]
    [InlineData("7分钟", 420)]
    [InlineData("03分05秒", 185)]
    [InlineData("19秒", 19)]
    [InlineData("0:01:02", 62)]
    [InlineData("07分60秒", null)]
    [InlineData("01小时60秒", null)]
    [InlineData("01小时4O秒", null)]
    [InlineData("08小时01秒", null)]
    [InlineData("07分1I秒", null)]
    [InlineData("67分", null)]
    [InlineData("900秒", null)]
    [InlineData("08:00:01", null)]
    [InlineData("25小时", null)]
    [InlineData(null, null)]
    public void OnlyCompleteAndPlausibleTimesAreUsed(string? timer, int? seconds)
    {
        TimeSpan? expected = seconds is { } value ? TimeSpan.FromSeconds(value) : null;
        Assert.Equal(expected, PetPatrol.Remaining(timer));
    }

    [Theory]
    [InlineData("01小时03分", 3780, 3839)]
    [InlineData("1小时59分钟", 7140, 7199)]
    [InlineData("00小时03分", 180, 239)]
    [InlineData("00小时40秒", 40, 40)]
    [InlineData("01小时42秒", 3642, 3642)]
    [InlineData("01:03:00", 3780, 3780)]
    [InlineData("03分00秒", 180, 180)]
    [InlineData("7分钟", 420, 420)]
    [InlineData("8小时", 28800, 28800)]
    [InlineData("08小时00分", 28800, 28800)]
    public void OnlyHoursWithMinutesNeedRoomForHiddenSeconds(string timer, int displayed, int upperBound)
    {
        Assert.Equal(TimeSpan.FromSeconds(displayed), PetPatrol.Remaining(timer));
        Assert.Equal(TimeSpan.FromSeconds(upperBound), PetPatrol.RemainingUpperBound(timer));
    }

    [LocalReplay]
    [InlineData("192534-056.png", 92 * 60 + 59)]
    [InlineData("203017-153.png", 27 * 60 + 48)]
    [InlineData("204439-623.png", 13 * 60 + 27)]
    [InlineData("205055-232.png", 7 * 60 + 10)]
    [InlineData("205055-845.png", 7 * 60 + 11)]
    [InlineData("205056-466.png", 7 * 60 + 10, "205055-845.png")]
    [InlineData("205500-050.png", 3 * 60 + 5)]
    [InlineData("205829-462.png", 119 * 60 + 59)]
    [InlineData("210548-322.png", 112 * 60 + 59)]
    [InlineData("211640-323.png", 101 * 60 + 59)]
    [InlineData("205055-845.png", 180, null, true)]
    public async Task HomeCountdownKeepsSecondsAndDoesNotStartAnotherPatrol(
        string file, int seconds, string? previous = null, bool unreadable = false)
    {
        string assets = Path.Combine(Root!, "assets");
        byte[] pixels = Capture(file);
        byte[] first = previous is null ? pixels : Capture(previous);
        await using var ocr = unreadable ? new OcrQueue(simulatedDelayMs: 1) : new OcrQueue(assets);
        using var pet = new PetPatrol(assets, ocr, "exp");
        var device = new MockTouch();
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        var start = DateTimeOffset.UtcNow;
        long until = Qpc.Now + Qpc.Milliseconds(6000);
        for (long i = 1; !pet.Completion.IsCompleted && Qpc.Now < until; i++)
        {
            Assert.True(touch.TryStamp(i, out var stamp));
            pet.Recognize(stamp, ocr.Submissions == 0 ? first : pixels);
            pet.Decide(stamp, touch);
            await Task.Delay(25);
        }
        await pet.Completion.WaitAsync(TimeSpan.FromSeconds(1));
        Assert.Empty(device.Presses);
        Assert.Equal(0, pet.UsedMaterials);
        Assert.NotNull(pet.RecheckAt);
        if (previous is not null || unreadable)
            Assert.Equal(2, ocr.Submissions);
        var delay = TimeSpan.FromSeconds(seconds + 8);
        Assert.InRange(pet.RecheckAt.Value, start + delay, DateTimeOffset.UtcNow + delay);

        static byte[] Capture(string name)
        {
            using var shot = Cv2.ImRead(Path.Combine(Root!, Folder, name));
            return SimulationReplay.ToCapture(shot);
        }
    }

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalReplayAttribute : TheoryAttribute
    {
        public LocalReplayAttribute()
        {
            string[] files = ["192534-056.png", "203017-153.png", "204439-623.png",
                "205055-232.png", "205055-845.png", "205056-466.png", "205500-050.png", "205829-462.png",
                "210548-322.png", "211640-323.png"];
            if (Root is not { } root || files.Any(file => !File.Exists(Path.Combine(root, Folder, file))) ||
                !File.Exists(Path.Combine(root, "assets/ocr/ppocrv6-small/det.onnx")))
                Skip = "需要本机 152 通灵兽倒计时实拍和识别素材。";
        }
    }
}
