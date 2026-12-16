using OpenCvSharp;

namespace Ninja3Worker;

internal static class WorkerScreenshot
{
    public static async Task<string> Capture(string folder, int index)
    {
        using var source = await new MuMuStartup(folder, index).OpenCapture();
        var pixels = new byte[FrameLoop.BufferSize];
        source.Capture(pixels);
        return Encode(pixels);
    }

    public static string Encode(byte[] pixels) => Convert.ToBase64String(EncodePng(pixels));

    internal static byte[] EncodePng(byte[] pixels)
    {
        using var upright = new Mat();
        GameScreenReader.CopyUpright(pixels, upright);
        using var image = upright.CvtColor(ColorConversionCodes.RGBA2BGR);
        Cv2.ImEncode(".png", image, out byte[] png);
        return png;
    }
}
