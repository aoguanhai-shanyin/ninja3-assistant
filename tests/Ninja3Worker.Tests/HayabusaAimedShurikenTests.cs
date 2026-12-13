using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaAimedShurikenTests
{
    // The first launched star in the recorded stationary formation at 1695.574s.
    private static readonly (int X, int Y)[] Others = [(570, 155), (655, 279), (103, 469), (665, 429), (156, 182), (283, 102)];
    private static readonly RopePosition Player = new(380, 397, 444, false, true);

    [Theory]
    [InlineData(true, true, 103, 323, true)]
    [InlineData(false, true, 103, 323, false)]  // ordinary unlit detector jitter
    [InlineData(true, false, 103, 323, false)]  // a cyan effect without the stationary formation
    [InlineData(true, true, 81, 323, false)]    // launching away
    [InlineData(true, true, 103, 310, false)]   // aimed over the player
    public void OnlyAnAlignedReleaseFromAnEstablishedFieldRequestsADodge(
        bool cyan, bool field, int launchX, int launchY, bool expected)
    {
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        var policy = new HayabusaAimedShuriken();
        var fixedStars = (field ? Others : Others[..1]).Select(s => Star(s.X, s.Y, 80, 40)).ToList();
        var before = fixedStars.Append(Star(92, 320, 90, 37)).ToArray();
        Assert.Null(Read(1, before));
        Assert.Null(Read(120, before));
        if (cyan) Cv2.Circle(frame, new Point(launchX, launchY), 12, new Scalar(30, 240, 255, 255), -1);
        var released = fixedStars.Append(Star(launchX, launchY, 94, 56)).ToArray();
        var action = Read(180, released);
        Assert.Equal(expected ? HayabusaMove.FlipDown : (HayabusaMove?)null, action);

        HayabusaMove? Read(int ms, HayabusaObject[] objects) => policy.Read(new(ms, 1, Qpc.Milliseconds(ms)),
            frame, true, Player, objects, [], 0, 0);
        static HayabusaObject Star(int x, int y, int w, int h) => new("shuriken",
            new(x - w / 2f, y - h / 2f, x + w / 2f, y + h / 2f, .9f));
    }
}
