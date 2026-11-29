using OpenCvSharp;

namespace Ninja3Worker;

internal static class HayabusaHitVision
{
    // Candidate coordinates are absolute. The caller copies a 27-pixel horizontal
    // and 12-row vertical halo for the detector's edge/fill checks.
    public static Rect SearchBounds(int width, int height, PlayerBody player)
    {
        int bodyX = (int)((player.Left + player.Right) / 2), bodyY = (int)((player.Top + player.Bottom) / 2);
        int left = Math.Max(30, bodyX - 33), right = Math.Min(width - 31, bodyX + 33);
        int top = Math.Max(72, bodyY - 106), bottom = Math.Min(Math.Min(height - 15, 530), bodyY - 22);
        return new(left, top, right - left + 1, bottom - top + 1);
    }

    public static ScreenPoint? Read(Mat rgba, PlayerBody player) => rgba.Type() == MatType.CV_8UC4
        ? Read(rgba, player, SearchBounds(rgba.Cols, rgba.Rows, player)) : null;

    public static unsafe ScreenPoint? Read(Mat rgba, PlayerBody player, Rect bounds, int originX = 0, int originY = 0)
    {
        int stride = checked((int)rgba.Step()), best = int.MinValue;
        int bodyX = (int)((player.Left + player.Right) / 2), bodyY = (int)((player.Top + player.Bottom) / 2);
        ScreenPoint? hit = null;
        for (int y = bounds.Top; y < bounds.Bottom; y++)
        {
            byte* row = (byte*)rgba.Ptr(y - originY);
            for (int x = bounds.Left; x < bounds.Right; x += 2)
            {
                byte* center = row + 4 * (x - originX), upper = center - 5 * stride, lower = center + 5 * stride;
                if (!Red(upper) || !Red(lower) || !Red(upper - 24) || !Red(lower + 24)) continue;
                int upperRed = 0, lowerRed = 0, strong = 0, middleRed = 0, fill = 0, dark = 0, outside = 0;
                for (int dx = -12; dx <= 12; dx += 2)
                {
                    byte* a = upper + dx * 4, b = lower + dx * 4, m = center + dx * 4;
                    if (Red(a)) upperRed++;
                    if (Red(b)) lowerRed++;
                    if (Strong(a)) strong++;
                    if (Strong(b)) strong++;
                    if (Red(m)) middleRed++;
                    if (m[1] > 115 && m[0] > 100 && m[1] - m[2] > 42 && m[0] - m[2] > 28) fill++;
                    if (m[1] < 105 && m[0] < 115 && m[2] < 145) dark++;
                    if (Red(m - 12 * stride)) outside++;
                    if (Red(m + 12 * stride)) outside++;
                }
                // The hit flash outlines a fixed trough. Red blades and gold skill effects can also have two bright edges.
                if (upperRed < 11 || lowerRed < 11 || strong < 14 || middleRed > 6 || fill + dark < 10 ||
                    (fill == 0 && dark < 11) || outside > 12) continue;
                int sideRed = 0;
                for (int dy = -5; dy <= 5; dy += 2)
                {
                    if (Red(center + dy * stride - 27 * 4)) sideRed++;
                    if (Red(center + dy * stride + 27 * 4)) sideRed++;
                }
                if (sideRed > 6) continue;
                int score = (upperRed + lowerRed + strong + fill + dark - middleRed - outside - sideRed) * 4 -
                    Math.Abs(x - bodyX) - Math.Abs(y + 65 - bodyY) / 2;
                if (score <= best) continue;
                best = score;
                hit = new ScreenPoint(x, y);
            }
        }
        return hit;
    }

    private static unsafe bool Red(byte* p) => p[0] > 82 && p[0] - p[1] > 34;
    private static unsafe bool Strong(byte* p) => p[0] - p[1] >= 55 && p[1] <= 115 && p[2] - p[1] >= -20;
}
