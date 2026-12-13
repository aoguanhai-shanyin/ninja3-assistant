using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaHealthBar : IDisposable
{
    private readonly Mat mask = new(), closed = new(), labels = new(), stats = new(), centers = new();
    private readonly Mat kernel = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 1));
    private readonly record struct Mark(int X, int Y, int Width);
    private readonly record struct Track(FrameStamp Last, FrameStamp Verified, Mark Mark, PlayerBody Body);
    private Track? brightTrack, lowTrack;

    public void Reset() => brightTrack = lowTrack = null;

    // When the low-health fill disappears during a hit, the current frame still shows the red trough.
    internal static PlayerBody? FromHitFlash(Mat image, bool rgba, PlayerBody recent)
    {
        var bounds = HayabusaHitVision.SearchBounds(image.Width, image.Height, recent);
        if (bounds.Width <= 0 || bounds.Height <= 0) return null;
        ScreenPoint? hit;
        if (rgba)
            hit = HayabusaHitVision.Read(image, recent, bounds);
        else
        {
            var region = new Rect(bounds.X - 27, bounds.Y - 12, bounds.Width + 54, bounds.Height + 24);
            using var source = new Mat(image, region);
            using var converted = source.CvtColor(ColorConversionCodes.BGR2RGBA);
            hit = HayabusaHitVision.Read(converted, recent, bounds, region.Left, region.Top);
        }
        if (hit is not { } center) return null;
        int y = center.Y + (RopeNearBar(image, center.X - 16, center.Y, rgba) ? 72 : 52);
        return new(center.X - recent.Width / 2, y - recent.Height / 2,
            center.X + recent.Width / 2, y + recent.Height / 2, .5f);
    }

    // A bar may be absent at full health or hidden by a projectile. Never return a previous position.
    public PlayerBody? Observe(FrameStamp frame, Mat image, bool rgba, PlayerBody? modelBody)
    {
        for (int pass = 0; pass < 2; pass++)
        {
            bool low = pass == 1;
            ref Track? track = ref (low ? ref lowTrack : ref brightTrack);
            if (track is { } prior && (prior.Last.Generation != frame.Generation ||
                Age(prior.Last) is <= 0 or > .38 || Age(prior.Verified) > 2.8))
                track = null;
            if (modelBody is null && track is null)
                continue;
            float modelX = modelBody is { } body ? (body.Left + body.Right) / 2 : track!.Value.Mark.X;
            float modelY = modelBody is { } b ? (b.Top + b.Bottom) / 2 : 0;
            int oldX = track?.Mark.X ?? (int)modelX;
            int left = Math.Max(0, (int)Math.Min(modelX, oldX) - 70);
            int right = Math.Min(image.Cols, (int)Math.Max(modelX, oldX) + 70);
            double dy = track is { } reference ? Math.Min(240, 1450 * Age(reference.Last) + 24) : 0;
            int top = Math.Max(72, (int)Math.Min(modelBody is null ? 530 : modelY - 110,
                track is { } before ? before.Mark.Y - dy - 85 : 530));
            int bottom = Math.Min(530, (int)Math.Max(modelBody is null ? 72 : modelY - 18,
                track is { } after ? after.Mark.Y + dy - 40 : 72));
            if (bottom <= top) continue;
            int count = FindBars(image, rgba, left, right, top, bottom, low);
            Mark? verified = null, continued = null;
            int verifiedCount = 0, continuedCount = 0;
            for (int i = 1; i < count; i++)
            {
                int x = stats.At<int>(i, 0) + left, y = stats.At<int>(i, 1) + top;
                int w = stats.At<int>(i, 2), h = stats.At<int>(i, 3), area = stats.At<int>(i, 4);
                if (h is < 3 or > 8 || area < .66 * w * h ||
                    (low ? w is < 5 or > 26 || w < 1.25 * h || !HasEmptySlot(image, x, y, w, h, rgba)
                         : w is < 17 or > 47 || w < 2.9 * h))
                    continue;
                // The bar stays above the player when the sprite turns upside down below the rope.
                var mark = new Mark(x + 16, y + (RopeNearBar(image, x, y, rgba) ? 75 : 55), w);
                if (modelBody is not null && Math.Abs(mark.X - modelX) <= 24 && Math.Abs(mark.Y - modelY) <= 27)
                {
                    verified = mark;
                    verifiedCount++;
                }
                if (track is { } seen && Math.Abs(mark.X - seen.Mark.X) <= 38 &&
                    Math.Abs(mark.Y - seen.Mark.Y) <= Math.Min(240, 1450 * Age(seen.Last) + 24) &&
                    (low || w >= .65 * seen.Mark.Width) && w <= seen.Mark.Width + 5)
                {
                    continued = mark;
                    continuedCount++;
                }
            }
            if (verifiedCount == 1 && verified is { } match && modelBody is { } measured)
            {
                track = new(frame, frame, match, measured);
                if (!low) lowTrack = track;
                return modelBody;
            }
            else if (continuedCount == 1 && continued is { } fresh && track is { } recent)
            {
                var recovered = new PlayerBody(fresh.X - recent.Body.Width / 2, fresh.Y - recent.Body.Height / 2,
                    fresh.X + recent.Body.Width / 2, fresh.Y + recent.Body.Height / 2, .5f);
                if (recovered.Left <= 0 || recovered.Right >= image.Cols || recovered.Top <= 70 || recovered.Bottom >= 555)
                    return modelBody;
                track = new(frame, recent.Verified, fresh, recent.Body);
                if (!low) lowTrack = track;
                return modelBody ?? recovered;
            }
            if (verifiedCount > 1 || continuedCount > 1) return modelBody;
        }
        return modelBody;

        double Age(FrameStamp reference) => Stopwatch.GetElapsedTime(reference.CapturedAt, frame.CapturedAt).TotalSeconds;
    }

    private unsafe int FindBars(Mat image, bool rgba, int left, int right, int top, int bottom, bool low)
    {
        int channels = rgba ? 4 : 3, stride = (int)image.Step();
        mask.Create(bottom - top, right - left, MatType.CV_8UC1);
        for (int y = top; y < bottom; y++)
        {
            byte* source = (byte*)image.Ptr(y) + left * channels;
            byte* dst = (byte*)mask.Ptr(y - top);
            for (int x = left; x < right; x++, source += channels, dst++)
            {
                int r = source[rgba ? 0 : 2], g = source[1], b = source[rgba ? 2 : 0];
                *dst = 0;
                bool yellow = g > 177 && r > 167 && g - b > 76 && r - b > 65 && Math.Abs(g - r) < 77;
                bool orange = r > 167 && r - g > 38 && r - b > 88 && g >= 54 && g - b > 8;
                if (!yellow && !(low && orange)) continue;
                byte* channel = source + (yellow ? 1 : rgba ? 0 : 2);
                int value = *channel;
                int above = Math.Min(channel[-3 * stride], Math.Min(channel[-4 * stride], channel[-5 * stride]));
                int below = Math.Min(channel[3 * stride], Math.Min(channel[4 * stride], channel[5 * stride]));
                if (value - above > 64 && value - below > 64)
                    *dst = 255;
            }
        }
        Cv2.MorphologyEx(mask, closed, MorphTypes.Close, kernel);
        return Cv2.ConnectedComponentsWithStats(closed, labels, stats, centers);
    }

    // At low HP the orange fill shrinks while the empty, dark-outlined trough keeps its width.
    private static unsafe bool HasEmptySlot(Mat image, int x, int y, int w, int h, bool rgba)
    {
        if (x + 43 >= image.Cols) return false;
        int channels = rgba ? 4 : 3;
        int stride = checked((int)image.Step());
        byte* row = (byte*)image.Ptr(y + h / 2) + x * channels;
        int start = Math.Max(14, w + 2), lines = 0, samples = 0;
        int fillRed = row[(w / 2) * channels + (rgba ? 0 : 2)];
        for (int col = start; col <= 31; col += 2)
        {
            byte* p = row + col * channels;
            int value = Gray(p), top = 255, bottom = 255;
            for (int off = 2; off <= 5; off++)
            {
                top = Math.Min(top, Gray(p - off * stride));
                bottom = Math.Min(bottom, Gray(p + off * stride));
            }
            int topSurface = Math.Max(value, Gray(p - 8 * stride));
            int bottomSurface = Math.Max(value, Gray(p + 8 * stride));
            if (fillRed - p[rgba ? 0 : 2] >= 55 && topSurface - top >= 9 && bottomSurface - bottom >= 9)
                lines++;
            samples++;
        }
        if (samples < 2 || lines * 4 < samples * 3) return false;
        int capped = 0;
        for (int dy = -1; dy <= 1; dy++)
        {
            byte* center = row + dy * stride;
            int edge = 255;
            for (int col = 31; col <= 38; col++) edge = Math.Min(edge, Gray(center + col * channels));
            int outside = (Gray(center + 40 * channels) + Gray(center + 42 * channels)) / 2;
            if (outside - edge >= 7) capped++;
        }
        return capped >= 2;

        int Gray(byte* pixel) => (77 * pixel[rgba ? 0 : 2] + 150 * pixel[1] + 29 * pixel[rgba ? 2 : 0] + 128) >> 8;
    }

    private static unsafe bool RopeNearBar(Mat image, int x, int y, bool rgba)
    {
        if (x < 110 || x + 130 > image.Cols) return false;
        int channels = rgba ? 4 : 3, stride = (int)image.Step();
        for (int row = y - 14; row <= y + 34; row++)
        {
            byte* pixel = (byte*)image.Ptr(row) + (x - 110) * channels;
            int dark = 0;
            for (int j = 0; j < 80; j++, pixel += 3 * channels)
            {
                int value = Gray(pixel);
                if (value < 85 && Gray(pixel - 7 * stride) - value > 25 && Gray(pixel + 7 * stride) - value > 25)
                    dark++;
            }
            if (dark >= 40) return true;
        }
        return false;

        int Gray(byte* p) => (77 * p[rgba ? 0 : 2] + 150 * p[1] + 29 * p[rgba ? 2 : 0] + 128) >> 8;
    }

    public void Dispose()
    {
        kernel.Dispose();
        centers.Dispose();
        stats.Dispose();
        labels.Dispose();
        closed.Dispose();
        mask.Dispose();
    }
}
