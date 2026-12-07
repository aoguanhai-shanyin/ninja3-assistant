using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class SimulatedFrames : IFrameSource, IFramePolicy, IDisposable
{
    private readonly int inferenceDelay;
    private readonly OcrQueue? ocr;
    private readonly Mat roi = new(24, 160, MatType.CV_8UC4, Scalar.Black);
    private GameScreen screen;

    public SimulatedFrames(int inferenceDelay, OcrQueue? ocr = null)
    {
        this.inferenceDelay = inferenceDelay;
        this.ocr = ocr;
    }

    public void Capture(Span<byte> pixels)
    {
        pixels[0] = 1;
    }

    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        if (pixels[0] != 1)
            throw new InvalidOperationException("Invalid mock frame");
        if (inferenceDelay > 0)
            Thread.Sleep(inferenceDelay);
        ocr?.Submit(stamp, "mock", roi);
        screen = new(stamp, GameScene.Battle, Jump: new(1095, 618), Slide: new(193, 626));
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (screen.Is(GameScene.Battle))
            screen.Tap(GameControl.Jump, touch);
    }

    public void Dispose() => roi.Dispose();
}
