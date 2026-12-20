using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceMountainGap
{
    internal static bool NeedsJumpOnly(Mat rgba, int progress)
    {
        // The first gap has its own two-tap crossing. After it a spike pair
        // leads straight into a low, narrow ledge. A weapon can remove both
        // spikes, and the ledge is below the camera at the top of a jump.
        if (progress is < 667 or > 671 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return false;

        // Identify the dark blue mountain backdrop even as the camera pans.
        // A lightning flash over bamboo has a much wider blue-green spread.
        return Share(rgba, new Rect(170, 152, 880, 264), static p =>
            p.Item0 < 43 && p.Item1 > p.Item0 + 17 && p.Item2 > 59 &&
            p.Item2 - p.Item1 is >= 24 and <= 63, 16) >= .50;
    }
}
