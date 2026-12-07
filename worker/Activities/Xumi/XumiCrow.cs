using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class XumiCrow : IDisposable
{
    internal enum Dodge { None, FlipDown, JumpCharge, Feather }
    internal readonly record struct Action(Dodge Kind, int ReturnDelay = 0, int Wave = 0);
    private static readonly Rect RightControl = new(1035, 575, 110, 110);
    private readonly Mat down;
    private readonly Mat up;
    private readonly Mat jump;
    private readonly Mat gray = new();
    private readonly Mat glyph = new();
    private readonly Mat scores = new();
    private readonly Mat mask = new();
    private readonly Mat labels = new();
    private readonly Mat stats = new();
    private readonly Mat centers = new();
    private readonly Mat closing = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(9, 5));
    private readonly HashSet<int> waves = [];
    private (int Wave, double Elapsed, Rect[] Feathers)? sample;
    private bool opening;
    private bool charge;

    public XumiCrow(string assets)
    {
        down = Control("down");
        up = Control("up");
        jump = Control("jump");

        Mat Control(string name)
        {
            var image = Cv2.ImRead(Path.Combine(assets, $"battle-{name}.png"), ImreadModes.Grayscale);
            if (image.Empty())
                throw new FileNotFoundException($"须弥幻境绳索控制模板缺失 {name}。");
            Cv2.InRange(image, new Scalar(200), new Scalar(255), image);
            return image;
        }
    }

    public Action Observe(Mat frame, FrameStamp stamp, long entered)
    {
        double elapsed = Stopwatch.GetElapsedTime(entered, stamp.CapturedAt).TotalSeconds;
        bool atOpening = !opening && elapsed is >= 0 and <= 3;
        bool chargeWindow = !charge && elapsed is >= 8.5 and <= 11;
        int wave = elapsed is >= 3 and <= 4.9 ? 1 : elapsed is >= 6 and <= 6.76 ? 3 : 0;
        if ((!atOpening && !chargeWindow && (wave == 0 || waves.Contains(wave))) || !Portrait(frame))
            return default;

        Cv2.CvtColor(frame, gray, ColorConversionCodes.RGBA2GRAY);
        if (Score(new(135, 575, 110, 110), down) < .92)
            return default;
        bool below = Score(RightControl, up) >= .92;
        bool above = !below && Score(RightControl, jump) >= .68;
        if (atOpening)
        {
            opening = below;
            if (above)
                return new(Dodge.FlipDown);
        }
        if ((!below && !above) || Rope() is not { } rope)
        {
            sample = null;
            return default;
        }
        if (chargeWindow && Charge(frame, rope))
        {
            if (above)
                return new(Dodge.JumpCharge);
            charge = true;
        }
        if (wave == 0 || waves.Contains(wave) || !below)
            return default;

        Rect[] current = FindFeathers(frame, rope);
        var previous = sample;
        sample = (wave, elapsed, current);
        if (previous is not { } history || history.Wave != wave || elapsed - history.Elapsed is < .010 or > .30)
            return default;
        double dt = elapsed - history.Elapsed;
        List<(double Error, int Current, int Prior, double Vx, double Vy)> pairs = [];
        for (int i = 0; i < current.Length; i++)
            for (int j = 0; j < history.Feathers.Length; j++)
            {
                Rect now = current[i], old = history.Feathers[j];
                double vx = (old.X - now.X) / dt, vy = (now.Y - old.Y) / dt;
                int dw = Math.Abs(now.Width - old.Width), dh = Math.Abs(now.Height - old.Height);
                if (vx is >= 650 and <= 1400 && vy / vx is >= .04 and <= .49 && dw <= 9 && dh <= 6)
                    pairs.Add((Math.Abs(vx - 950) + 22 * (dw + dh), i, j, vx, vy));
            }
        HashSet<int> seen = [], used = [];
        List<(Rect Box, double Vx, double Vy)> tracks = [];
        foreach (var pair in pairs.OrderBy(item => item.Error).ThenBy(item => item.Current).ThenBy(item => item.Prior))
        {
            if (seen.Contains(pair.Current) || used.Contains(pair.Prior))
                continue;
            seen.Add(pair.Current);
            used.Add(pair.Prior);
            tracks.Add((current[pair.Current], pair.Vx, pair.Vy));
        }
        var low = tracks.Where(track => track.Vy / track.Vx is >= .28 and <= .49 && Crosses(track, 43, 89, 0, .25)).ToArray();
        if (low.Any(track => track.Box.X <= 270))
        {
            waves.Add(wave);
            return default;
        }
        if (!low.Any(track => Crosses(track, 43, 89, .08, .25)))
            return default;
        foreach (int delay in new[] { 360, 300, 420, 260, 480, 540 })
        {
            double seconds = delay / 1000d;
            if (!tracks.Any(track => Crosses(track, -57, -12, .14, seconds + .15) ||
                Crosses(track, 43, 89, seconds + .12, seconds + .32)))
                return new(Dodge.Feather, delay, wave);
        }
        return default;

        static bool Crosses((Rect Box, double Vx, double Vy) track, int top, int bottom, double start, double end)
        {
            double first = Math.Max(start, (track.Box.X - 270) / track.Vx);
            double last = Math.Min(end, (track.Box.Right - 205) / track.Vx);
            return first <= last && track.Box.Y + track.Vy * first <= bottom && track.Box.Bottom + track.Vy * last >= top;
        }
    }

    public void Accepted(Action action)
    {
        if (action.Kind == Dodge.FlipDown) opening = true;
        if (action.Kind == Dodge.JumpCharge) charge = true;
        if (action.Kind == Dodge.Feather) waves.Add(action.Wave);
    }

    public void Reset()
    {
        opening = charge = false;
        sample = null;
        waves.Clear();
    }

    internal bool CanFlipUp(Mat rgba)
    {
        using var control = new Mat(rgba, RightControl);
        Cv2.CvtColor(control, gray, ColorConversionCodes.RGBA2GRAY);
        return ScoreRegion(gray, up) >= .92;
    }

    private double Score(Rect box, Mat template)
    {
        using var region = new Mat(gray, box);
        return ScoreRegion(region, template);
    }

    private double ScoreRegion(Mat region, Mat template)
    {
        Cv2.InRange(region, new Scalar(200), new Scalar(255), glyph);
        Cv2.MatchTemplate(glyph, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double value);
        return value;
    }

    private unsafe int? Rope()
    {
        Span<double> darkness = stackalloc double[330];
        Span<double> smooth = stackalloc double[330];
        for (int i = 0; i < darkness.Length; i++)
        {
            byte* row = (byte*)gray.Ptr(200 + i);
            int count = 0;
            for (int x = 100; x < 1180; x++)
                if (row[x] < 30) count++;
            darkness[i] = count / 1080d;
        }
        smooth.Clear();
        for (int i = 0; i < darkness.Length; i++)
            for (int j = Math.Max(0, i - 2); j <= Math.Min(darkness.Length - 1, i + 2); j++)
                smooth[i] += darkness[j] / 5;
        double best = 0;
        int at = 0;
        for (int i = 9; i < smooth.Length - 9; i++)
        {
            double contrast = smooth[i] - (smooth[i - 9] + smooth[i + 9]) / 2;
            if (contrast > best)
            {
                best = contrast;
                at = i;
            }
        }
        return best >= .60 && smooth[at] >= .78 ? 200 + at : null;
    }

    private bool Charge(Mat frame, int rope)
    {
        Rect region = new(500, rope - 54, 740, 15);
        MakeMask(frame, region, static p => p.Item0 >= 190 && p.Item1 >= 50 && p.Item2 >= 50 &&
            p.Item0 - p.Item1 >= 38 && p.Item0 - p.Item2 >= 30);
        int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centers);
        List<ScreenPoint> eyes = [];
        for (int i = 1; i < count; i++)
        {
            if (stats.At<int>(i, 2) is < 3 or > 8 || stats.At<int>(i, 3) is < 2 or > 7 || stats.At<int>(i, 4) is < 7 or > 28)
                continue;
            int x = (int)centers.At<double>(i, 0) + region.X, y = (int)centers.At<double>(i, 1) + region.Y;
            if (WeekendVision.Share(frame, new(x - 5, y + 8, 11, 24), static p => p.Item1 < 66 && p.Item2 < 66) >= .78)
                eyes.Add(new(x, y));
        }
        return eyes.Any(a => eyes.Any(b => b.X - a.X is >= 81 and <= 93 && Math.Abs(b.Y - a.Y) <= 5));
    }

    private Rect[] FindFeathers(Mat frame, int rope)
    {
        Rect region = new(125, Math.Max(0, rope - 220), 820, rope + 125 - Math.Max(0, rope - 220));
        MakeMask(frame, region, static p => p.Item0 >= 125 && p.Item0 - p.Item1 >= 80 && p.Item0 - p.Item2 >= 60);
        Cv2.MorphologyEx(mask, mask, MorphTypes.Close, closing);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        List<Rect> found = [];
        foreach (var contour in contours)
        {
            Rect box = Cv2.BoundingRect(contour);
            if (box.Width is < 47 or > 83 || box.Height is < 12 or > 33 || Cv2.ContourArea(contour) is < 290 or > 730)
                continue;
            Size2f axes = Cv2.MinAreaRect(contour).Size;
            if (Math.Max(axes.Width, axes.Height) < 2.6 * Math.Min(axes.Width, axes.Height))
                continue;
            Line2D line = Cv2.FitLine(contour, DistanceTypes.L2, 0, .01, .01);
            if (Math.Abs(line.Vx) >= .7 && line.Vy / line.Vx is >= -.46 and <= .02)
                found.Add(new(box.X + region.X, box.Y + region.Y - rope, box.Width, box.Height));
        }
        return found.ToArray();
    }

    private unsafe void MakeMask(Mat frame, Rect area, Func<Vec4b, bool> predicate)
    {
        mask.Create(area.Height, area.Width, MatType.CV_8UC1);
        for (int y = 0; y < area.Height; y++)
        {
            Vec4b* source = (Vec4b*)frame.Ptr(area.Y + y) + area.X;
            byte* destination = (byte*)mask.Ptr(y);
            for (int x = 0; x < area.Width; x++)
                destination[x] = predicate(source[x]) ? (byte)255 : (byte)0;
        }
    }

    private static bool Portrait(Mat frame) =>
        WeekendVision.Share(frame, new(390, 30, 10, 12), static p => p.Item0 >= 90 && p.Item0 - p.Item1 >= 45 && p.Item0 - p.Item2 >= 32) >= .55 &&
        WeekendVision.Share(frame, new(393, 50, 9, 13), static p => p.Item0 >= 150 && p.Item0 - p.Item1 >= 65 && p.Item0 - p.Item2 >= 40) >= .34 &&
        WeekendVision.Share(frame, new(403, 53, 11, 11), Feather) >= .75 &&
        WeekendVision.Share(frame, new(381, 72, 13, 13), Feather) >= .36 &&
        WeekendVision.Share(frame, new(422, 77, 23, 13), static p => p.Item2 >= 135 && p.Item2 - p.Item0 >= 35 && p.Item0 - p.Item1 >= 18) >= .45;

    private static bool Feather(Vec4b p) => WeekendVision.Minimum(p) >= 105 && WeekendVision.Maximum(p) - WeekendVision.Minimum(p) <= 55;

    public void Dispose()
    {
        foreach (Mat image in new[] { down, up, jump, gray, glyph, scores, mask, labels, stats, centers, closing })
            image.Dispose();
    }
}
