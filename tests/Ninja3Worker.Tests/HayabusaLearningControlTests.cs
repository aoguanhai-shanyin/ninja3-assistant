using System.Collections.Concurrent;
using System.Text.Json;
using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaLearningControlTests
{
    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 190)]
    [InlineData(2, 1090)]
    public async Task AcceptsOnceAndConfirmsPhysicalDown(int action, int x)
    {
        var receipts = new ConcurrentQueue<bool>();
        var downTimes = new ConcurrentQueue<long?>();
        var control = new HayabusaLearningControl((name, value) =>
        {
            if (name != "hayabusa_action") return;
            var json = JsonSerializer.SerializeToElement(value);
            var down = json.GetProperty("startedQpc");
            downTimes.Enqueue(down.ValueKind == JsonValueKind.Number ? down.GetInt64() : null);
            receipts.Enqueue(json.GetProperty("delivered").GetBoolean());
        });
        var mock = new MockTouch();
        using var touch = new TouchLoop(mock);
        await touch.Initialized;
        using var pixels = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var message = JsonDocument.Parse($$"""{"sequence":5,"generation":1,"action":{{action}}}""");
        Assert.True(touch.TryStamp(5, out var stamp));
        var screen = new GameScreen(stamp, GameScene.Battle, DodgeControls: new(false));
        control.Observe(screen, pixels, touch, stamp.CapturedAt);
        control.Receive(message.RootElement);
        Assert.True(SpinWait.SpinUntil(() => !receipts.IsEmpty, 1000));
        control.Receive(message.RootElement);
        Assert.Equal(new[] { true, false }, receipts);
        Assert.Equal(action != 0, downTimes.First() is > 0);
        Assert.Null(downTimes.Last());
        Assert.Equal(x == 0 ? 0 : 1, mock.DownCount);
        if (x != 0) Assert.Equal(new ScreenPoint(x, 630), mock.LastPoint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OptionalNinjutsuRequiresReadyHudAndPreservesDodge(bool ready)
    {
        var receipts = new ConcurrentQueue<(string Name, object Value)>();
        var skill = new ScreenPoint(74, 335);
        var control = new HayabusaLearningControl((name, value) => receipts.Enqueue((name, value)),
            readNinjutsu: _ => (ready ? skill : null, null));
        var mock = new MockTouch();
        using var touch = new TouchLoop(mock);
        await touch.Initialized;
        using var pixels = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var message = JsonDocument.Parse("""{"sequence":1,"generation":1,"action":1,"ninjutsu":true}""");
        Assert.True(touch.TryStamp(1, out var frame));
        var previous = frame with { Sequence = 0, CapturedAt = frame.CapturedAt - Qpc.Milliseconds(250) };
        control.Observe(new(previous, GameScene.Battle, DodgeControls: new(false)), pixels, touch, previous.CapturedAt);
        // Cold JSON metadata generation can consume the 500 ms observation window.
        // Capture the receipt now and inspect it after submitting the next frame.
        object firstObservation = receipts.Single().Value;
        receipts.Clear();
        Assert.True(touch.TryStamp(1, out frame));
        control.Observe(new(frame, GameScene.Battle, DodgeControls: new(false)), pixels, touch, frame.CapturedAt);
        control.Receive(message.RootElement);
        Assert.True(SpinWait.SpinUntil(() => receipts.Count == 3, 1000));
        Assert.Equal(JsonValueKind.Null, JsonSerializer.SerializeToElement(firstObservation).GetProperty("ninjutsu").ValueKind);
        JsonElement Last(string name) => JsonSerializer.SerializeToElement(receipts.Last(x => x.Name == name).Value);
        var result = Last("hayabusa_ninjutsu");
        Assert.Equal(ready, result.GetProperty("delivered").GetBoolean());
        Assert.Equal(ready, result.GetProperty("startedQpc").ValueKind == JsonValueKind.Number);
        Assert.True(Last("hayabusa_action").GetProperty("delivered").GetBoolean());
        Assert.Contains(new ScreenPoint(190, 630), mock.Presses);
        Assert.Equal(ready, mock.Presses.Contains(skill));
        control.Receive(message.RootElement);
        Assert.False(Last("hayabusa_ninjutsu").GetProperty("delivered").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PauseAndSceneExitRevokeObservations(bool pause)
    {
        bool? accepted = null;
        var control = new HayabusaLearningControl((name, value) =>
        {
            if (name == "hayabusa_action")
                accepted = JsonSerializer.SerializeToElement(value).GetProperty("delivered").GetBoolean();
        });
        var mock = new MockTouch();
        using var touch = new TouchLoop(mock);
        await touch.Initialized;
        using var pixels = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Assert.True(touch.TryStamp(1, out var stamp));
        control.Observe(new(stamp, GameScene.Battle, DodgeControls: new(false)), pixels, touch, stamp.CapturedAt);
        if (pause) await touch.Pause();
        else control.Clear();
        using var message = JsonDocument.Parse("""{"sequence":1,"generation":1,"action":2}""");
        control.Receive(message.RootElement);
        Assert.False(accepted);
        Assert.Equal(0, mock.DownCount);
    }

    [Fact]
    public async Task RecordsThePlayfieldFromTheDecisionFrame()
    {
        JsonElement observation = default;
        var control = new HayabusaLearningControl((_, value) => observation = JsonSerializer.SerializeToElement(value),
            recordPlayfield: true, readNinjutsu: _ => (new ScreenPoint(55, 62), null));
        using var touch = new TouchLoop(new MockTouch());
        await touch.Initialized;
        using var pixels = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        Cv2.Rectangle(pixels, new Rect(0, 60, 1280, 520), new Scalar(255, 0, 0, 255), -1);
        Assert.True(touch.TryStamp(1, out var frame));
        control.Observe(new(frame, GameScene.Battle, DodgeControls: new(false)), pixels, touch, frame.CapturedAt);
        using var sample = Cv2.ImDecode(observation.GetProperty("playfield").GetBytesFromBase64(), ImreadModes.Color);
        Assert.Equal(new Size(320, 130), sample.Size());
        var color = Cv2.Mean(sample);
        Assert.True(color.Val2 > 245 && color.Val0 < 5 && color.Val1 < 5);
        using var hud = Cv2.ImDecode(observation.GetProperty("ninjutsuHud").GetBytesFromBase64(), ImreadModes.Color);
        Assert.Equal(new Size(180, 440), hud.Size());
        Assert.True(hud.At<Vec3b>(100, 50).Item2 > 245);
        Assert.True(hud.At<Vec3b>(20, 50).Item2 < 5);
    }
}
