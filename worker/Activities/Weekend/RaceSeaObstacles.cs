using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceSeaObstacles
{
    internal static bool HasRisingSpikes(Mat rgba, int progress)
    {
        bool surf = progress is >= 350 and <= 430;
        bool pier = progress is >= 450 and <= 515;
        if ((!surf && !pier) || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;

        // Rising poles and pier spikes have different heights. The camera can
        // also shift the final group of poles down to the pier's sampling band.
        var rows = rgba.AsRows<Vec4b>();
        if (!(surf && Pair(rows, 304)) && !Pair(rows, 382)) return false;

        // The same progress can be bamboo or a cave launcher. Check the sea
        // on the approach and below the deck before suppressing any slides.
        int water = 0;
        for (int x = 320; x <= 1088; x += 24)
        {
            if (Water(rows[460][x])) water++;
            if (Water(rows[534][x])) water++;
            if (Water(rows[559][x])) water++;
        }
        return water >= 58;

        static bool Water(Vec4b p) =>
            p.Item0 < 65 && p.Item1 > 120 && p.Item2 > 164 && p.Item2 >= p.Item1 + 14;
    }

    // The dark cores are about 12 pixels wide, with 113-134 pixels between
    // centres. Do not renew a jump for two poles already behind the runner.
    private static bool Pair(MatRowAccessor<Vec4b> rows, int top)
    {
        int previous = 0, width = 0;
        for (int x = 280; x <= 1094; x += 2)
        {
            if (x < 1094 && Maximum(rows[top + 60][x]) <= 56)
            {
                int dark = 0;
                for (int y = top; y <= top + 100; y += 10)
                    if (Maximum(rows[y][x]) <= 56) dark++;
                if (dark >= 9)
                {
                    width++;
                    continue;
                }
            }
            if (width is >= 2 and <= 9)
            {
                int center = x - width - 1;
                // An intro banner can leave thin gaps in large black areas.
                // Require clear sides at two heights, allowing one occlusion.
                int left = (center & ~1) - 16, open = 0;
                if (Maximum(rows[top + 10][left]) > 95) open++;
                if (Maximum(rows[top + 10][left + 32]) > 95) open++;
                if (Maximum(rows[top + 60][left]) > 95) open++;
                if (Maximum(rows[top + 60][left + 32]) > 95) open++;
                if (open >= 3)
                {
                    if (center >= 500 && center - previous is >= 108 and <= 140) return true;
                    previous = center;
                }
            }
            width = 0;
        }
        return false;
    }
}
