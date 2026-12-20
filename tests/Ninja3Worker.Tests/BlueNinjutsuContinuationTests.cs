using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class BlueNinjutsuContinuationTests : IDisposable
{
    private static readonly ScreenPoint Stage = new(82, 338);
    private static readonly Scalar Blue = new(35, 171, 245, 255);
    private readonly Mat rgba = new(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.Black);
    private BlueNinjutsuContinuation chain;

    private void Show(int remaining)
    {
        rgba.SetTo(Scalar.Black);
        Cv2.Circle(rgba, new Point(82, 338), 49, Blue, -1);
        Point[] feathers = [new(153, 393), new(171, 356), new(173, 319), new(164, 287)];
        foreach (var center in feathers.Take(remaining))
        {
            Cv2.Circle(rgba, center, 11, Blue, -1);
            Cv2.Circle(rgba, center, 7, Scalar.White, -1);
        }
    }

    [Fact]
    public void AnOwlCutInIsNotAContinuationButAMaskedFeatherStripCanStillCast()
    {
        Show(0);
        Assert.True(chain.CanPress(rgba, Stage, Qpc.Now, null, out _));
        Cv2.Rectangle(rgba, new Rect(592, 482, 240, 112), Scalar.White, -1);
        Cv2.Rectangle(rgba, new Rect(832, 482, 240, 112), Blue, -1);
        Assert.False(chain.CanPress(rgba, Stage, Qpc.Now, null, out _));
        Assert.False(chain.CanPress(rgba, new(78, 345), Qpc.Now, null, out _));
        Assert.True(chain.CanPress(rgba, new(75, 374), Qpc.Now, null, out _));
        Cv2.Circle(rgba, new Point(82, 338), 49, new Scalar(230, 54, 212, 255), -1);
        Assert.True(chain.CanPress(rgba, Stage, Qpc.Now, null, out _));
    }

    [Fact]
    public void OnlyDeliveredFollowUpsWaitForTheNextFeatherAndTheCooldownSweep()
    {
        long start = Qpc.Now;
        var delivered = Task.FromResult(true);
        Show(4);
        Assert.True(chain.CanPress(rgba, Stage, start, null, out int remaining));
        Assert.Equal(4, remaining);
        chain.Submitted(remaining, start);
        long next = start + Qpc.Milliseconds(300);
        Assert.True(chain.CanPress(rgba, Stage, next, Task.FromResult(false), out _));
        Assert.False(chain.CanPress(rgba, Stage, next, delivered, out _));
        Assert.True(chain.CanPress(rgba, Stage, start + Qpc.Milliseconds(1800), delivered, out _));

        foreach (int count in new[] { 3, 2, 1 })
        {
            Show(count);
            Assert.False(chain.CanPress(rgba, Stage, start + Qpc.Milliseconds(300), delivered, out _));
            Cv2.Rectangle(rgba, new Rect(42, 329, 13, 13), Scalar.Black, -1);
            start += Qpc.Milliseconds(1400);
            Assert.False(chain.CanPress(rgba, Stage, start, delivered, out _));
            Show(count);
            Assert.True(chain.CanPress(rgba, Stage, start, delivered, out remaining));
            Assert.Equal(count, remaining);
            chain.Submitted(remaining, start);
        }
        Show(0);
        Assert.True(chain.CanPress(rgba, Stage, start + Qpc.Milliseconds(300), delivered, out _));
    }

    public void Dispose() => rgba.Dispose();
}
