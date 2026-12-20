using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class SquadEquipFailureTests
{
    private const string Home = "tests/fixtures/evidence/2026-11-29/ocr-static/04-home.png";
    private const string Squad = "tests/fixtures/evidence/2026-12-05/weekend-brawl-squad/";
    private const string Failure = "tests/fixtures/evidence/2026-12-19/weekend-185/squad-ten-missing-weapon.png";

    [Fact]
    public void OnlyAnUndeliveredEquipCanReuseTheIdenticalPromptOnAFreshFrame()
    {
        using var evidence = new Mat(40, 100, MatType.CV_8UC4, Scalar.Black);
        using var current = evidence.Clone();
        var prompt = new FrameStamp(1, 7, Qpc.Now);
        var next = prompt with { Sequence = 2, CapturedAt = prompt.CapturedAt + Qpc.Milliseconds(200) };
        var missed = Task.FromResult(false);
        Assert.True(CanRetry(next, missed));
        Assert.False(CanRetry(next, Task.FromResult(true)));
        Assert.False(CanRetry(next, new TaskCompletionSource<bool>().Task));
        Assert.False(CanRetry(next, null));
        Assert.False(CanRetry(prompt, missed));
        Assert.False(CanRetry(next with { Generation = 8 }, missed));
        Assert.False(CanRetry(next with { CapturedAt = prompt.CapturedAt + Qpc.Milliseconds(1501) }, missed));
        current.Set(20, 30, new Vec4b(1, 0, 0, 0));
        Assert.False(CanRetry(next, missed));

        bool CanRetry(FrameStamp stamp, Task<bool>? result) =>
            BountySquadSelection.CanRepeatEquip(prompt, stamp, result, evidence, current);
    }

    [LocalReplay]
    public Task MissingWeaponEndsTheEquipAttemptWithoutAnotherTapOrAConfirmedSquad() =>
        CheckMissingWeapon(new MockTouch());

    [LocalReplay]
    public async Task ExpiredEquipConfirmationCanRetryUntilTheFirstDeliveredPress()
    {
        var device = new MockTouch { ExpireOnce = [new(810, 530)] };
        await CheckMissingWeapon(device);
        Assert.Empty(device.ExpireOnce);
    }

    private static async Task CheckMissingWeapon(MockTouch device)
    {
        string assets = Path.Combine(Root!, "assets");
        await using var ocr = new OcrQueue(assets);
        var memory = new BountySquadMemory { Squad = 4 };
        using var navigation = new TaskMenuNavigation(assets, ocr, squadMemory: memory);
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        long sequence = 0;
        await ExpectPress(Home, new(154, 646));
        await ExpectPress(Squad + "list-ten.png", new(825, 612));
        await ExpectPress(Squad + "ten-preview-live.png", new(1135, 680));
        await ExpectPress(Squad + "ten-confirm-live.png", new(810, 530));

        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => Feed(Failure));
        Assert.Contains("未装备武器", error.Message);
        Assert.Null(memory.Squad);
        Assert.True(navigation.NeedsSquad(10));
        Assert.Equal(4, device.DownCount);
        Assert.Equal(4, device.UpCount);

        async Task ExpectPress(string path, ScreenPoint target)
        {
            int count = device.UpCount;
            await Feed(path);
            Assert.Equal(count + 1, device.UpCount);
            Assert.Equal(target, device.LastPoint);
        }

        async Task Feed(string path)
        {
            using var image = Cv2.ImRead(Path.Combine(Root!, path));
            var pixels = SimulationReplay.ToCapture(image);
            int count = device.UpCount;
            long deadline = Qpc.Now + Qpc.Milliseconds(5000);
            while (Volatile.Read(ref device.UpCount) == count && Qpc.Now < deadline)
            {
                Assert.True(touch.TryStamp(++sequence, out var stamp));
                navigation.Recognize(stamp, pixels);
                navigation.PrepareSquad(stamp, touch, 10, "周末活动", null);
                await Task.Delay(50);
            }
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

    private sealed class LocalReplayAttribute : FactAttribute
    {
        public LocalReplayAttribute()
        {
            string[] required = [Home, Squad + "list-ten.png", Squad + "ten-preview-live.png",
                Squad + "ten-confirm-live.png", Failure, "assets/ocr/ppocrv6-small/det.onnx"];
            if (Root is not { } root || required.Any(path => !File.Exists(Path.Combine(root, path))))
                Skip = "需要小队 10 启用步骤、185 未装备武器提示和 OCR 模型。";
        }
    }
}
