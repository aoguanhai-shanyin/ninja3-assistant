using OpenCvSharp;

namespace Ninja3Worker;

// The ring describes charge, not the identity of a character or the scene's permission to cast.
internal static class NinjutsuGauge
{
    // A partially filled gauge uses gray up to 220. Treating it as white can cause
    // continuous attempts while the real final segment is still empty.
    internal static bool White(Vec4b pixel) =>
        Maximum(pixel) >= 228 && Minimum(pixel) >= 195 && Maximum(pixel) - Minimum(pixel) <= 50;

    internal static bool HasArt(Mat rgba, int x, int y)
    {
        int visible = 0;
        for (int dy = -20; dy <= 20; dy += 5)
        for (int dx = -20; dx <= 20; dx += 5)
        {
            var p = rgba.At<Vec4b>(y + dy, x + dx);
            if (Maximum(p) - Minimum(p) > 40 && ++visible >= 6) return true;
        }
        return false;
    }

    private static readonly (double X, double Y)[] Angles = Enumerable.Range(0, 48)
        .Select(i => (Math.Cos(i * Math.Tau / 48), Math.Sin(i * Math.Tau / 48))).ToArray();
    private static readonly (int X, int Y, int Radius)[] Slots =
        [(64, 68, 50), (64, 220, 50), (64, 362, 50), (75, 334, 57), (82, 338, 64), (75, 374, 58)];
    private const int RingThickness = 9;
    private static readonly Dictionary<int, Point[]> RingOffsets = Slots
        .SelectMany(g => new[] { g.Radius, g.Radius - 8, g.Radius + 8 }).Distinct()
        .ToDictionary(radius => radius, radius => Angles.SelectMany(angle => Enumerable.Range(-4, RingThickness)
            .Select(offset => new Point((int)Math.Round((radius + offset) * angle.X),
                (int)Math.Round((radius + offset) * angle.Y)))).ToArray());

    internal static ScreenPoint? FindFull(Mat rgba, bool knownLowerSkill = false, bool includePortrait = true)
    {
        foreach (var (x, y, r) in Slots)
        {
            if (y == 220 && !includePortrait) continue;
            // The large blue follow-up button at y374 keeps a white ring after all its charges are spent.
            if (y == 374 && !knownLowerSkill) continue;
            if (IsFull(rgba, x, y, r)) return new(x, y);
        }
        return null;
    }

    internal static bool IsFull(Mat rgba, int x, int y, int r)
    {
        if (x < 0 || x + r + 12 >= rgba.Width || y < r + 3 || y + r + 12 >= rgba.Height) return false;
        // The gauge fills counterclockwise towards the top separator. The first segment to its right fills last.
        bool filled = false;
        for (int radius = r - 3; radius <= r + 3 && !filled; radius++)
            filled = Lit(rgba.At<Vec4b>(y - (int)Math.Round(radius * Math.Cos(Math.PI / 30)),
                x + (int)Math.Round(radius * Math.Sin(Math.PI / 30))));
        if (!filled) return false;
        if (!HasRing(rgba, x, y, r, Lit, .96) || !HasRing(rgba, x, y, r - 8, Dark, .90) ||
            !HasRing(rgba, x, y, r + 8, Dark, .90)) return false;
        // A cut-in can draw a blank white circle instead of the rope's primary icon.
        if (y is 334 or 338 && HasBlueCutIn(rgba)) return false;
        return y != 334 || HasArt(rgba, x, y) || HasRing(rgba, x, y, r, Gold, .1);

        static bool Lit(Vec4b p) => Gold(p) || White(p);
    }

    // Blue Dragon's cut-in keeps the same white outline as a charged primary.
    // Its large white lettering over blue artwork identifies the animation even
    // if the worker joined after the first press. A white ring alone is valid.
    internal static unsafe bool HasBlueCutIn(Mat rgba)
    {
        if (rgba.Width < 1080 || rgba.Height < 600) return false;
        int white = 0, blue = 0;
        for (int y = 482; y < 594; y += 8)
        {
            var row = (Vec4b*)rgba.Ptr(y);
            for (int x = 592; x < 1072; x += 8)
            {
                var p = row[x];
                if (White(p)) white++;
                else if (p.Item2 > 145 && p.Item2 - p.Item0 > 45) blue++;
            }
        }
        GC.KeepAlive(rgba);
        return white >= 168 && blue >= 168;
    }

    internal static bool StillCharged(Mat rgba, ScreenPoint center)
    {
        // A HUD-reported ready point alone cannot authorize an extra press.
        // Require the original icon and a full, dark-bordered charge on this frame.
        if (center.X < 22 || center.Y < 22 || center.X + 22 >= rgba.Width ||
            center.Y + 22 >= rgba.Height || !HasArt(rgba, center.X, center.Y)) return false;
        foreach (var (x, y, radius) in Slots)
            if (Math.Abs(x - center.X) <= 7 && Math.Abs(y - center.Y) <= 7 && IsFull(rgba, x, y, radius))
                return true;
        return center.X < 145 && center.Y <= 110 &&
            BattleNinjutsuReader.HasBoundedCharge(rgba, center, 48, allowWhiteCharge: true);
    }

    internal static bool HasGold(Mat rgba, ScreenPoint center)
    {
        int r = Array.Find(Slots, g => g.X == center.X && g.Y == center.Y).Radius;
        return r > 0 && HasRing(rgba, center.X, center.Y, r, Gold, .1);
    }

    private static bool HasRing(Mat frame, int x, int y, int radius, Func<Vec4b, bool> predicate, double threshold) =>
        Ring(frame, x, y, radius, predicate, (int)Math.Ceiling(threshold * Angles.Length)) >= threshold;

    private static unsafe double Ring(Mat frame, int x, int y, int radius, Func<Vec4b, bool> predicate,
        int minimumHits = 0)
    {
        byte* pixels = (byte*)frame.Data;
        long stride = frame.Step();
        int width = frame.Width, height = frame.Height;
        int hits = 0;
        var offsets = RingOffsets[radius];
        for (int sample = 0; sample < offsets.Length; sample += RingThickness)
        {
            for (int i = sample; i < sample + RingThickness; i++)
            {
                int row = y + offsets[i].Y;
                int column = x + offsets[i].X;
                if ((uint)row < height && (uint)column < width &&
                    predicate(((Vec4b*)(pixels + row * stride))[column]))
                {
                    hits++;
                    break;
                }
            }
            if (minimumHits != 0)
            {
                if (hits >= minimumHits) break;
                if (hits + Angles.Length - 1 - sample / RingThickness < minimumHits) return 0;
            }
        }
        return (double)hits / Angles.Length;
    }

    internal static bool Gold(Vec4b p) => p.Item0 >= 216 && p.Item1 >= 135 && p.Item0 - p.Item1 >= 14 && p.Item0 - p.Item2 >= 75;
    private static bool Dark(Vec4b p) => Maximum(p) < 65;
    private static int Minimum(Vec4b p) => Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
    private static int Maximum(Vec4b p) => Math.Max(p.Item0, Math.Max(p.Item1, p.Item2));
}
