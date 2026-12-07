using OpenCvSharp;

namespace Ninja3Worker;

// Same cadence as the replayed weekend RaceRopeTraversal: no down input on a rope.
internal sealed class WeekendRopeTraversal(string assets) : IDisposable
{
    private readonly Mat[] platforms = LoadPlatforms(assets);
    private readonly Mat resized = new(), scores = new(), difference = new();
    private long lastHop;

    internal static unsafe bool HasRope(Mat gray)
    {
        Span<int> dark = stackalloc int[355];
        dark.Clear();
        for (int y = 0; y < dark.Length; y++)
        {
            byte* row = (byte*)gray.Ptr(y + 205);
            for (int x = 135; x < 1145; x += 7)
                if (row[x] < 45) dark[y]++;
        }
        for (int y = 13; y + 13 < dark.Length; y++)
            if (dark[y] >= 99 && dark[y + 2] >= 99 && dark[y - 12] <= 50 && dark[y + 12] <= 50)
                return true;
        return false;
    }

    internal bool Hop(FrameStamp frame, Mat gray, ScreenPoint player, TouchLoop touch, long now)
    {
        if (now - lastHop < Qpc.Milliseconds(480)) return false;
        long until = frame.CapturedAt + Qpc.Milliseconds(265);
        if (now - frame.CapturedAt > Qpc.Milliseconds(70)) return false;
        TouchStep first = Jump(15);
        if (first.Release > until) return false;
        TouchStep second = Jump(155);
        bool doubleHop = second.Release <= until && HasUpperPlatform(gray, player);
        if (!touch.Submit(new(frame, now, until, 5, false, doubleHop ? [first, second] : [first]))) return false;
        lastHop = now;
        return true;

        TouchStep Jump(int ms) => new(1090, 630, now + Qpc.Milliseconds(ms), now + Qpc.Milliseconds(ms + 18),
            now + Qpc.Milliseconds(ms + 35), ms == 15);
    }

    internal bool HasUpperPlatform(Mat gray, ScreenPoint player)
    {
        int foot = Math.Clamp(player.Y + 90, 260, 580);
        int left = Math.Max(100, player.X - 60), right = Math.Min(1100, player.X + 280);
        int top = Math.Max(160, foot - 280);
        using var area = new Mat(gray, new Rect(left, top, right - left, foot - 30 - top));
        Cv2.Resize(area, resized, default, .5, .5, InterpolationFlags.Area);
        foreach (var template in platforms)
        {
            if (template.Width >= resized.Width || template.Height >= resized.Height) continue;
            Cv2.MatchTemplate(resized, template, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double likeness, out _, out Point location);
            int x = left + 2 * location.X;
            if (likeness < .82 || x + 2 * template.Width < player.X || x > player.X + 180) continue;
            using var candidate = new Mat(resized, new Rect(location.X, location.Y, template.Width, template.Height));
            Cv2.Absdiff(candidate, template, difference);
            // The lava rope can correlate with the underside of a grass platform but is much darker.
            if (Cv2.Mean(difference).Val0 <= 23) return true;
        }
        return false;
    }

    private static Mat[] LoadPlatforms(string assets)
    {
        List<Mat> templates = [];
        foreach (string name in new[] { "platform-grass", "platform-snow" })
        {
            string path = Path.Combine(assets, "weekend-rope", name + ".png");
            if (!File.Exists(path)) continue;
            using var original = Cv2.ImRead(path, ImreadModes.Grayscale);
            foreach (double size in new[] { .425, .50, .575 })
            {
                var scaled = new Mat();
                Cv2.Resize(original, scaled, default, size, size, InterpolationFlags.Area);
                templates.Add(scaled);
            }
        }
        return templates.ToArray();
    }

    public void Reset() => lastHop = 0;

    public void Dispose()
    {
        foreach (var image in platforms) image.Dispose();
        difference.Dispose();
        scores.Dispose();
        resized.Dispose();
    }
}
