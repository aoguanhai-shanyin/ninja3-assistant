using OpenCvSharp;

namespace Ninja3Worker;

// Silver Owl keeps its timer and artwork through a cast. One visible feather
// is spent per follow-up, starting at the top. Other chains have no such HUD.
internal struct BlueNinjutsuContinuation
{
    private static readonly Point[] Feathers = [new(153, 393), new(171, 356), new(173, 319), new(164, 287)];
    private int previousCount;
    private long submittedAt;

    internal readonly bool CanPress(Mat? rgba, ScreenPoint point, long capturedAt, Task<bool>? previousPress,
        out int remaining)
    {
        remaining = 0;
        if (rgba is null || Math.Abs(point.X - 82) > 7 || Math.Abs(point.Y - 338) > 7 ||
            rgba.Width < 188 || rgba.Height < 408 ||
            WeekendVision.Share(rgba, new(57, 312, 52, 53), static p =>
                p.Item2 > 175 && p.Item1 > 105 && p.Item2 - p.Item0 > 40, step: 2) < .18)
            return true;

        // A tap shifts the feathers several pixels. Sample each entire glyph
        // and require both the white stroke and its cyan border.
        var rows = rgba.AsRows<Vec4b>();
        foreach (Point feather in Feathers)
        {
            int white = 0, cyan = 0;
            for (int y = feather.Y - 14; y <= feather.Y + 14; y += 2)
            for (int x = feather.X - 14; x <= feather.X + 14; x += 2)
            {
                Vec4b p = rows[y][x];
                if (p.Item0 >= 180 && p.Item1 >= 210 && p.Item2 >= 240) white++;
                if (p.Item2 > 180 && p.Item1 > 135 && p.Item2 > p.Item0 + 30 && p.Item1 > p.Item0 + 9) cyan++;
            }
            if (white < 19 || cyan < 17) break;
            remaining++;
        }
        // A valid continuation can have its entire feather strip occluded.
        if (remaining == 0) return !NinjutsuGauge.HasBlueCutIn(rgba);

        // The left side of the icon stays shaded until the cooldown sweep clears.
        if (WeekendVision.Share(rgba, new(42, 329, 13, 13), static p => p.Item2 > 160, step: 2) < .40)
            return false;
        if (previousCount == 0 || previousPress is not { IsCompletedSuccessfully: true, Result: true }) return true;

        // Effects sometimes conceal a feather well before the next charge is
        // usable. Permit another attempt if a delivered tap did not spend one.
        return capturedAt - submittedAt >= Qpc.Milliseconds(remaining < previousCount ? 1250 : 1700);
    }

    internal void Submitted(int remaining, long capturedAt)
    {
        previousCount = remaining;
        submittedAt = capturedAt;
    }
}
