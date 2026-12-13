using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaLightningTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HeldSwordRequiresASmallRedEyeInTheSilhouetteAboveTheHalo(bool rgba)
    {
        using var image = new Mat(360, 640, rgba ? MatType.CV_8UC4 : MatType.CV_8UC3, Color(90, 160, 238));
        var head = new Rect(94, 181, 21, 17);
        var eye = new Rect(103, 188, 2, 2);
        var halos = new List<(int, int)> { (118, 126) };
        image.Rectangle(eye, Color(211, 52, 105), -1);
        Assert.False(HayabusaLightning.HasCasterEye(image, rgba, 220, halos));
        image.Rectangle(head, Color(37, 52, 123), -1);
        Assert.False(HayabusaLightning.HasCasterEye(image, rgba, 220, halos));
        image.Rectangle(eye, Color(211, 52, 105), -1);
        Assert.True(HayabusaLightning.HasCasterEye(image, rgba, 220, halos));
        Assert.False(HayabusaLightning.HasCasterEye(image, rgba, 190, halos));
        Assert.False(HayabusaLightning.HasCasterEye(image, rgba, 220, [(200, 210)]));
        image.Rectangle(new Rect(101, 186, 8, 8), Color(211, 52, 105), -1);
        Assert.False(HayabusaLightning.HasCasterEye(image, rgba, 220, halos));

        Scalar Color(int red, int green, int blue) => rgba ? new(red, green, blue, 255) : new(blue, green, red);
    }
}
