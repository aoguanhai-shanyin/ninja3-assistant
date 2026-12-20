using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceMountainFork
{
    internal static bool NeedsJumpOnly(Mat rgba, int progress)
    {
        // By the time the low ring scrolls above the bottom edge a scheduled
        // dive can already be in flight. Use the cliff and the open sky on its
        // right just before the fork. Release once past the first ring.
        if (progress is < 630 or > 635 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4) return false;

        // The sea also has blue sky. Require the dark peak on the left and
        // a bright patch on the right, on the same grid as the mountain rope.
        return Share(rgba, new Rect(135, 124, 240, 216), static p =>
            p.Item0 < 44 && p.Item1 < 115 && p.Item2 >= 68 && p.Item2 > p.Item1 + 19 &&
            p.Item1 > p.Item0 + 20, 12) >= .25 &&
            Share(rgba, new Rect(675, 124, 420, 216), static p =>
                p.Item0 <= 95 && p.Item1 >= 132 && p.Item2 >= 180 &&
                p.Item2 > p.Item1 + 19 && p.Item1 > p.Item0 + 24, 12) >= .55;
    }
}
