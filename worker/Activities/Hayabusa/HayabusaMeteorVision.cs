using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaMeteorVision : IDisposable
{
    private const int Left = 114, Top = 82;
    private readonly Mat half = new(), white = new(236, 583, MatType.CV_8UC1), closed = new();
    private readonly Mat kernel = Cv2.GetStructuringElement(MorphShapes.Ellipse, new Size(3, 3));
    private readonly record struct Head(PlayerBody Box, double X, double Y, double Tilt);
    private readonly record struct History(int Id, Head Head, double Vx, double Vy, int Hits);
    private readonly List<Head> visible = [];
    private List<History> previous = [], current = [];
    private readonly List<HayabusaTrack> confirmed = [];
    private FrameStamp? last;
    private int nextId;

    // Two consecutive measured displacements are required. No extrapolated observation is returned.
    public IReadOnlyList<HayabusaTrack> Update(FrameStamp frame, Mat image, bool rgba)
    {
        if (last is { } seen && seen.Generation == frame.Generation && seen.CapturedAt == frame.CapturedAt)
            return confirmed;
        double dt = last is { } prior && frame.Generation == prior.Generation
            ? Stopwatch.GetElapsedTime(prior.CapturedAt, frame.CapturedAt).TotalSeconds : 0;
        if (dt is <= 0 or > .18) previous.Clear();
        last = frame;
        confirmed.Clear();
        visible.Clear();
        current.Clear();
        ReadHeads(image, rgba);
        for (int i = 0; i < visible.Count; i++)
        {
            Head head = visible[i];
            double best = double.PositiveInfinity, second = double.PositiveInfinity;
            int winner = -1;
            for (int j = 0; j < previous.Count; j++)
            {
                double error = PairError(previous[j], head, dt);
                if (error < best) { second = best; best = error; winner = j; }
                else if (error < second) second = error;
            }
            // A neighbor from the same volley must also prefer this head over its alternatives.
            if (winner >= 0 && second - best >= 6)
                for (int j = 0; j < visible.Count; j++)
                    if (i != j && PairError(previous[winner], visible[j], dt) < best + 6)
                    {
                        winner = -1;
                        break;
                    }
            if (winner < 0 || second - best < 6)
            {
                current.Add(new(--nextId, head, 0, 0, 1));
                continue;
            }
            var lastHead = previous[winner];
            double vx = (head.X - lastHead.Head.X) / dt, vy = (head.Y - lastHead.Head.Y) / dt;
            // Keep the measured velocity; use the last two intervals to avoid a one-frame contour shift.
            if (lastHead.Hits >= 2)
            {
                vx = .65 * vx + .35 * lastHead.Vx;
                vy = .65 * vy + .35 * lastHead.Vy;
            }
            int hits = lastHead.Hits + 1;
            current.Add(new(lastHead.Id, head, vx, vy, hits));
            if (hits >= 3)
                confirmed.Add(new(lastHead.Id, new("blackfire", head.Box), head.X, head.Y, vx, vy, hits));
        }
        (previous, current) = (current, previous);
        return confirmed;
    }

    private static double PairError(History previous, Head head, double dt)
    {
        double dx = head.X - previous.Head.X, dy = head.Y - previous.Head.Y;
        if (dx >= -Math.Max(1.5, 150 * dt) || dy <= Math.Max(1, 95 * dt) ||
            -dx > 1750 * dt + 3 || dy > 1750 * dt + 3 || dy / -dx is < .25 or > 2.2 ||
            Math.Abs(head.Tilt - previous.Head.Tilt) > .65)
            return double.PositiveInfinity;
        if (previous.Hits == 1)
            return Math.Abs(dx * previous.Head.Tilt + dy) + .20 * double.Hypot(dx, dy);
        double error = double.Hypot(dx - previous.Vx * dt, dy - previous.Vy * dt);
        return error <= 13 + 540 * dt ? error : double.PositiveInfinity;
    }

    private unsafe void ReadHeads(Mat image, bool rgba)
    {
        using var band = new Mat(image, new Rect(Left, Top, 1166, 472));
        Cv2.Resize(band, half, white.Size(), interpolation: InterpolationFlags.Area);
        int channels = half.Channels(), red = rgba ? 0 : 2, blue = rgba ? 2 : 0;
        int width = half.Cols, height = half.Rows, stride = (int)half.Step();
        byte* source = (byte*)half.Data;
        for (int y = 0; y < height; y++)
        {
            byte* p = source + y * stride, row = (byte*)white.Ptr(y);
            for (int x = 0; x < width; x++, p += channels)
                row[x] = p[1] >= 192 && p[blue] >= 205 && p[red] >= 190 &&
                    p[red] >= p[1] - 14 && p[blue] >= p[red] - 10 ? (byte)255 : (byte)0;
        }
        Cv2.MorphologyEx(white, closed, MorphTypes.Close, kernel);
        Cv2.FindContours(closed, out Point[][] components, out _, RetrievalModes.External,
            ContourApproximationModes.ApproxNone);
        foreach (var points in components)
        {
            Rect bounds = Cv2.BoundingRect(points);
            if (bounds.Width < 9 || bounds.Height < 7) continue;
            var m = Cv2.Moments(points);
            if (m.M00 < 20) continue;
            double mx = m.M10 / m.M00, my = m.M01 / m.M00;
            double xx = m.Mu20 / m.M00, yy = m.Mu02 / m.M00, xy = m.Mu11 / m.M00;
            double halfTrace = (xx + yy) / 2, radius = double.Hypot((xx - yy) / 2, xy);
            double major = halfTrace + radius, minor = halfTrace - radius;
            if (xy >= 0 || minor <= 0 || major < 1.7 * 1.7 * minor) continue;
            double tilt = (major - xx) / -xy;
            if (tilt is <= .25 or >= 2.3) continue;
            double ax = -1 / Math.Sqrt(1 + tilt * tilt), ay = -tilt * ax;
            if (!HasRim(-1) || !HasRim(1)) continue;

            // Bound the leading white pixels only. The long black tail and the magenta impact smoke
            // do not represent the projectile head.
            double first = double.NegativeInfinity, lastPoint = double.PositiveInfinity;
            foreach (var p in points)
            {
                double projection = p.X * ax + p.Y * ay;
                first = Math.Max(first, projection);
                lastPoint = Math.Min(lastPoint, projection);
            }
            double cut = first - Math.Clamp(.22 * (first - lastPoint), 3, 15);
            int x0 = int.MaxValue, x1 = -1, y0 = int.MaxValue, y1 = -1;
            foreach (var p in points)
            {
                if (p.X * ax + p.Y * ay < cut) continue;
                x0 = Math.Min(x0, p.X); x1 = Math.Max(x1, p.X);
                y0 = Math.Min(y0, p.Y); y1 = Math.Max(y1, p.Y);
            }
            var box = new PlayerBody(Left + 2 * x0, Top + 2 * y0, Left + 2 * (x1 + 1), Top + 2 * (y1 + 1), .5f);
            visible.Add(new(box, (box.Left + box.Right) / 2, (box.Top + box.Bottom) / 2, tilt));

            bool HasRim(int side)
            {
                bool violet = false, dark = false;
                for (int probe = -1; probe <= 1; probe++)
                {
                    double along = .45 * probe * Math.Sqrt(major);
                    double x = mx + along * ax, y = my + along * ay;
                    int purplePixels = 0, darkPixels = 0;
                    for (int offset = 2; offset <= 29; offset++)
                    {
                        int px = (int)Math.Round(x + side * offset * ay), py = (int)Math.Round(y - side * offset * ax);
                        if ((uint)px >= width || (uint)py >= height) continue;
                        byte* pixel = source + py * stride + channels * px;
                        int b = pixel[blue], g = pixel[1], r = pixel[red];
                        if (b > r + 7 && r > g + 6 && b > g + 24) purplePixels++;
                        if (g < 34 && r < 65 && b < 94) darkPixels++;
                    }
                    violet |= purplePixels >= 2;
                    dark |= darkPixels >= 2;
                    if (violet && dark) return true;
                }
                return false;
            }
        }
    }

    public void Reset()
    {
        last = null;
        previous.Clear();
        current.Clear();
        confirmed.Clear();
    }

    public void Dispose()
    {
        kernel.Dispose();
        closed.Dispose();
        white.Dispose();
        half.Dispose();
    }
}
