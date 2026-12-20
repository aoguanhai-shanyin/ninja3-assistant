using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal sealed class RaceMountainGap
{
    private long lastApproach;

    public void Reset() => lastApproach = 0;

    internal bool Read(Mat rgba, int progress, long at)
    {
        if (NeedsJumpOnly(rgba, progress))
        {
            lastApproach = at;
            return true;
        }

        // A second break can follow the axe. Lightning often hides the sky
        // during the landing. Only extend a recently seen mountain approach,
        // and yield to regular movement on the continuous sloping floor.
        return progress is >= 672 and <= 677 && lastApproach != 0 && at > lastApproach &&
            at - lastApproach <= Qpc.Milliseconds(1500) &&
            rgba.Width == FrameLoop.Width && rgba.Height == FrameLoop.Height &&
            rgba.Type() == MatType.CV_8UC4 && !HasContinuousFloor(rgba);
    }

    private static bool HasContinuousFloor(Mat rgba)
    {
        // Look for the bright blue lip and the dark rock underneath it.
        // The HUD can cover part of the platform at the bottom of the frame.
        var rows = rgba.AsRows<Vec4b>();
        int supported = 0;
        for (int x = 556; x < 848; x += 16)
        for (int y = 364; y <= 652; y += 8)
        {
            var p = rows[y][x];
            if (p.Item0 >= 43 || p.Item1 < 78 || p.Item1 - p.Item0 <= 56 ||
                p.Item2 - p.Item1 is < 15 or > 68) continue;
            if (!Rock(rows[y + 24][x]) && !Rock(rows[y + 40][x]) && !Rock(rows[y + 56][x])) continue;
            if (++supported >= 13) return true;
            break;
        }
        return false;

        static bool Rock(Vec4b p) => p.Item0 < 32 && p.Item1 <= 36 && p.Item2 < 84;
    }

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
