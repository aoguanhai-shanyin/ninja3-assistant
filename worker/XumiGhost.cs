using System.Diagnostics;
using System.Numerics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class XumiGhost(string assets) : IDisposable
{
    private readonly Mat gray = new();
    private readonly Mat thumbnail = new();
    private readonly Mat mask = new();
    private readonly Mat glyph = new();
    private readonly Mat scores = new();
    private readonly Mat labels = new();
    private readonly Mat stats = new();
    private readonly Mat centroids = new();
    private readonly Mat close = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(5, 5));
    private readonly Mat spriteClose = Cv2.GetStructuringElement(MorphShapes.Rect, new Size(3, 3));
    private readonly Mat down = Template(assets, "battle-down");
    private readonly Mat up = Template(assets, "battle-up");
    private readonly Mat jump = Template(assets, "battle-jump");
    private (long At, int Player, ScreenPoint Blade, ScreenPoint Control)? previous;
    private (long At, int X)? upperPlayer;
    private long accepted;
    private long lastFrame;

    public ScreenPoint? Observe(Mat frame, FrameStamp stamp)
    {
        if (stamp.CapturedAt <= lastFrame)
            return null;
        lastFrame = stamp.CapturedAt;
        Cv2.CvtColor(frame, gray, ColorConversionCodes.RGBA2GRAY);
        using var portrait = new Mat(gray, new Rect(384, 32, 52, 46));
        Cv2.Resize(portrait, thumbnail, new(9, 8), interpolation: InterpolationFlags.Area);
        ulong hash = 0;
        for (int y = 0; y < 8; y++)
            for (int x = 0; x < 8; x++)
                hash = (hash << 1) | (thumbnail.At<byte>(y, x + 1) > thumbnail.At<byte>(y, x) ? 1UL : 0);
        if (BitOperations.PopCount(hash ^ 0xe6ada751d91556d1UL) > 4 || !Arrow(190, down))
        {
            previous = null;
            upperPlayer = null;
            return null;
        }
        bool below = Arrow(1088, up);
        if (!below && !Arrow(1088, jump))
        {
            previous = null;
            upperPlayer = null;
            return null;
        }
        if (stamp.CapturedAt - accepted < Qpc.Milliseconds(800))
            return null;
        int? height = Rope(frame);
        if (height is not { } rope)
        {
            previous = null;
            return null;
        }
        if (below)
            upperPlayer = null;
        int? position = below ? PlayerBelow(frame, rope) : PlayerAbove(frame, rope, stamp.CapturedAt);
        if (position is not { } player || Blade(frame, rope, player, below) is not { } obstacle)
        {
            previous = null;
            return null;
        }
        ScreenPoint point = below ? new(1088, 630) : new(190, 630);
        var last = previous;
        if (last?.Control != point)
            last = null;
        double elapsed = last is { } prior ? Stopwatch.GetElapsedTime(prior.At, stamp.CapturedAt).TotalSeconds : 0;
        if (last is null || elapsed >= .06)
            previous = (stamp.CapturedAt, player, obstacle, point);
        if (last is not { } earlier || elapsed is < .06 or > .36 ||
            Math.Abs(player - earlier.Player) > 65 || Math.Abs(obstacle.Y - earlier.Blade.Y) > 65)
            return null;
        int gap = obstacle.X - player;
        double approaching = (earlier.Blade.X - earlier.Player - gap) / elapsed;
        if (gap < -25 || gap > (below ? 300 : 220) || approaching < 130 || (gap - 45) / approaching > .65)
            return null;
        Rect landing = below ? new(player - 90, rope - 122, 180, 132) :
            new(player - 90, rope + 6, 180, Math.Min(566, rope + 132) - rope - 6);
        return WeekendVision.Share(frame, landing, Red) <= .035 ? point : null;
    }

    public void Accepted(FrameStamp frame)
    {
        accepted = frame.CapturedAt;
        previous = null;
        upperPlayer = null;
    }

    public void Reset()
    {
        lastFrame = accepted = 0;
        previous = null;
        upperPlayer = null;
    }

    private int? PlayerBelow(Mat frame, int rope)
    {
        Rect band = new(180, rope - 44, 765, 28);
        var bars = Components(frame, band, static p => p.Item0 >= 200 && p.Item1 is >= 95 and <= 235 && p.Item2 <= 120)
            .Where(box => box.Width is >= 8 and <= 32 && box.Height is >= 3 and <= 5 &&
                box.Area >= box.Width * box.Height * .7 && box.Y > 0 && box.Bottom < band.Height)
            .Where(box => DarkBorder(box)).Select(box => band.X + box.X + 16).ToArray();
        if (bars.Length != 0)
            return bars.Length == 1 ? bars[0] : null;
        var white = Components(frame, new(180, rope - 5, 765, 70),
            static p => WeekendVision.Minimum(p) >= 190 && WeekendVision.Maximum(p) - WeekendVision.Minimum(p) <= 42);
        var hooks = white.Where(box => box.Y is >= 1 and <= 12 && box.Width is >= 10 and <= 28 &&
            box.Height is >= 21 and <= 43 && box.Area / (double)(box.Width * box.Height) is >= .24 and <= .7)
            .Select(box => 180 + box.Center).ToArray();
        if (hooks.Length != 0)
            return hooks.Length == 1 ? hooks[0] : null;
        Rect region = new(180, rope - 52, 765, 154);
        var blue = CyanSilhouette(frame, region, 55, 100);
        var markers = blue.Where(box => box.Y <= 29 && box.Width is >= 35 and <= 65 &&
            box.Height is >= 24 and <= 55 && box.Area is >= 340 and <= 1100 && box.Bottom is >= 44 and <= 68 &&
            HasCyan(frame, box.In(region), 100));
        var armor = blue.Where(box => box.Y is >= 72 and <= 92 && box.Width is >= 14 and <= 34 &&
            box.Height is >= 16 and <= 37 && box.Area is >= 145 and <= 380);
        var heads = blue.Where(box => box.Y is >= 97 and <= 118 && box.Width is >= 25 and <= 42 &&
            box.Height is >= 25 and <= 46 && box.Area is >= 380 and <= 980);
        var leads = (from head in heads from body in armor
                     where head.Center - body.Center is >= 7 and <= 30 &&
                         markers.Any(marker => marker.Center - head.Center is >= 10 and <= 48)
                     select 180 + (body.Center + head.Center) / 2).Distinct().ToArray();
        if (leads.Length == 1)
            return leads[0];
        var boots = white.Where(box => box.Y is >= 16 and <= 28 && box.Width is >= 20 and <= 32 &&
            box.Height is >= 18 and <= 31 && box.Area is >= 165 and <= 280);
        var clothes = white.Where(box => box.Y is >= 55 and <= 63 && box.Width is >= 9 and <= 21 &&
            box.Height is >= 5 and <= 11 && box.Area is >= 24 and <= 85);
        var tucked = new HashSet<int>();
        foreach (var boot in boots.Where(boot => clothes.Any(body => boot.Center - body.Center is >= -6 and <= 25)))
        {
            int x = 180 + boot.Center;
            var face = Components(frame, new(x, rope + 55, 40, 24), static p =>
                p.Item0 >= 150 && p.Item1 >= 105 && p.Item2 >= 65 && p.Item0 - p.Item1 >= 10 &&
                p.Item1 - p.Item2 >= 9 && p.Item0 - p.Item2 <= 85);
            foreach (var patch in face.Where(box => box.Center is >= 8 and <= 33 && box.Width is >= 13 and <= 21 &&
                box.Height is >= 10 and <= 17 && box.Area is >= 85 and <= 160))
                tucked.Add(x + patch.Center - 12);
        }
        return tucked.Count == 1 ? tucked.First() : null;

        bool DarkBorder(Component box)
        {
            double above = WeekendVision.Share(frame, new(band.X + box.X, band.Y + box.Y - 1, box.Width, 1),
                static p => WeekendVision.Maximum(p) < 145);
            double below = WeekendVision.Share(frame, new(band.X + box.X, band.Y + box.Bottom, box.Width, 1),
                static p => WeekendVision.Maximum(p) < 145);
            return (above + below) / 2 >= .8;
        }
    }

    private int? PlayerAbove(Mat frame, int rope, long at)
    {
        int? recent = upperPlayer is { } pos && at - pos.At <= Qpc.Milliseconds(360) ? pos.X : null;
        int left = recent is { } x ? Math.Max(180, x - 75) : 180, right = recent is { } y ? Math.Min(945, y + 75) : 945;
        var light = Components(frame, new(left, rope - 82, right - left, 80),
            static p => WeekendVision.Minimum(p) >= 180 && WeekendVision.Maximum(p) - WeekendVision.Minimum(p) <= 55);
        var heads = light.Where(box => box.Y is >= 8 and <= 22 && box.Width is >= 12 and <= 22 &&
            box.Height is >= 8 and <= 13 && box.Area is >= 65 and <= 135);
        var bodies = light.Where(box => box.Y is >= 37 and <= 52 && box.Width is >= 10 and <= 38 &&
            box.Height is >= 14 and <= 38 && box.Area is >= 90 and <= 360).ToArray();
        int[] known = heads.Where(head => bodies.Any(body => body.Center - head.Center is >= -48 and <= 5))
            .Select(head => left + head.Center).ToArray();
        if (known.Length == 1)
        {
            upperPlayer = (at, known[0]);
            return known[0];
        }
        if (known.Length == 0 && recent is { } tracked && bodies.Any(body => Math.Abs(tracked - left - body.Center) <= 42))
            return tracked;
        Rect region = new(180, rope - 128, 765, 116);
        var blue = CyanSilhouette(frame, region, 78, 250);
        if (blue.Length == 0)
            return null;
        var primary = blue.Where(box => box.Y is >= 9 and <= 27 && box.Width is >= 54 and <= 74 &&
            box.Height is >= 53 and <= 72 && box.Area is >= 950 and <= 1580 && HasCyan(frame, box.In(region), 290));
        var armor = blue.Where(box => box.Y is >= 64 and <= 86 && box.Width is >= 16 and <= 77 &&
            box.Height is >= 12 and <= 38 && box.Area is >= 150 and <= 560 && HasCyan(frame, box.In(region), 45));
        known = primary.Where(head => armor.Any(body => head.Center - body.Center is >= 17 and <= 68))
            .Select(head => 153 + head.Center).ToArray();
        if (known.Length != 0)
            return known.Length == 1 ? known[0] : null;
        Rect headBand = new(180, rope - 120, 765, 63), armorBand = new(180, rope - 65, 765, 41);
        var upper = CyanSilhouette(frame, headBand, 63, 350).Where(box => box.Y is >= 6 and <= 17 &&
            box.Width is >= 54 and <= 74 && box.Height is >= 45 and <= 58 && box.Area is >= 950 and <= 1520 &&
            HasCyan(frame, box.In(headBand), 350));
        var lower = CyanSilhouette(frame, armorBand, 41, 140).Where(box => box.Y <= 9 &&
            box.Width is >= 62 and <= 94 && box.Height is >= 25 and <= 41 && box.Area is >= 460 and <= 930 &&
            HasCyan(frame, box.In(armorBand), 140));
        known = upper.Where(head => lower.Any(body => head.Center - body.Center is >= 23 and <= 65))
            .Select(head => 153 + head.Center).ToArray();
        return known.Length == 1 ? known[0] : null;
    }

    private ScreenPoint? Blade(Mat frame, int rope, int player, bool below)
    {
        if (below)
        {
            int left = Math.Max(180, player + 70), right = Math.Min(1210, player + 690);
            if (right - left < 190)
                return null;
            int top = rope - 4, bottom = Math.Min(565, rope + 185);
            var upper = Components(frame, new(left, 0, right - left, rope - 160), Red, close).Where(IsBlade).ToArray();
            return Components(frame, new(left, top, right - left, bottom - top), Red, close)
                .Where(box => IsBlade(box) && box.X >= 8 && box.X + box.Width <= right - left - 8 &&
                    box.Y + box.Height / 2 - 4 is >= 30 and <= 135 &&
                    upper.Any(other => Math.Abs(other.Center - box.Center) <= 65))
                .OrderBy(box => box.X).Select(box => (ScreenPoint?)new ScreenPoint(left + box.X, top + box.Y + box.Height / 2))
                .FirstOrDefault();
        }
        else
        {
            int left = player - 25, width = Math.Min(1210, player + 630) - left;
            if (width < 160)
                return null;
            int top = rope - 144;
            return Components(frame, new(left, top, width, 146), Red, close)
                .Where(box => box.Width is >= 95 and <= 220 && box.Height >= 62 && box.Area >= 5000 &&
                    box.Bottom >= 95 && left + box.X + box.Width >= player + 75)
                .OrderBy(box => box.X).Select(box => (ScreenPoint?)new ScreenPoint(left + box.X, top + box.Y + box.Height / 2))
                .FirstOrDefault();
        }

        static bool IsBlade(Component box) =>
            box.Width is >= 85 and <= 190 && box.Height is >= 72 and <= 175 && box.Area >= 2500;
    }

    private static int? Rope(Mat frame)
    {
        var full = Profile(130, 1150);
        if (full.Dark >= .65 && full.Edge >= .36)
            return full.Row;
        var segments = new[] { Profile(130, 440), Profile(440, 760), Profile(760, 1150) };
        var strongest = segments.MaxBy(item => item.Edge);
        return strongest.Edge >= .8 && (segments.Count(item => Math.Abs(item.Row - strongest.Row) <= 3 && item.Edge >= .34) >= 2 ||
            strongest.Edge >= .9 && full.Dark >= .45 && full.Edge >= .42 && Math.Abs(full.Row - strongest.Row) <= 3) ? strongest.Row : null;

        (int Row, double Dark, double Edge) Profile(int left, int right)
        {
            Span<double> darkness = stackalloc double[230];
            for (int y = 0; y < darkness.Length; y++)
                darkness[y] = WeekendVision.Share(frame, new(left, 280 + y, right - left, 1),
                    static p => WeekendVision.Maximum(p) < 38, step: 3);
            Span<double> smooth = stackalloc double[230];
            smooth.Clear();
            for (int i = 0; i < darkness.Length; i++)
                for (int j = Math.Max(0, i - 2); j <= Math.Min(darkness.Length - 1, i + 2); j++)
                    smooth[i] += darkness[j] / 5;
            int row = 12;
            double edge = double.NegativeInfinity;
            for (int y = 12; y < 218; y++)
            {
                double value = smooth[y] - (smooth[y - 10] + smooth[y + 10]) / 2;
                if (value > edge)
                    (row, edge) = (y, value);
            }
            return (280 + row, smooth[row], edge);
        }
    }

    private unsafe Component[] Components(Mat frame, Rect area, Func<Vec4b, bool> predicate, Mat? kernel = null)
    {
        mask.Create(area.Height, area.Width, MatType.CV_8UC1);
        for (int y = 0; y < area.Height; y++)
        {
            Vec4b* source = (Vec4b*)frame.Ptr(area.Y + y) + area.X;
            byte* destination = (byte*)mask.Ptr(y);
            for (int x = 0; x < area.Width; x++)
                destination[x] = predicate(source[x]) ? (byte)255 : (byte)0;
        }
        if (kernel is not null)
            Cv2.MorphologyEx(mask, mask, MorphTypes.Close, kernel);
        int count = Cv2.ConnectedComponentsWithStats(mask, labels, stats, centroids);
        var found = new Component[count - 1];
        for (int i = 1; i < count; i++)
            found[i - 1] = new(stats.At<int>(i, 0), stats.At<int>(i, 1), stats.At<int>(i, 2), stats.At<int>(i, 3), stats.At<int>(i, 4));
        return found;
    }

    private bool Arrow(int x, Mat arrow)
    {
        using var region = new Mat(gray, new Rect(x - 65, 570, 130, 120));
        Cv2.InRange(region, new Scalar(200), new Scalar(255), glyph);
        Cv2.MatchTemplate(glyph, arrow, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double value);
        return value >= .9;
    }

    private static Mat Template(string folder, string name)
    {
        Mat image = Cv2.ImRead(Path.Combine(folder, name + ".png"), ImreadModes.Grayscale);
        Cv2.InRange(image, new Scalar(200), new Scalar(255), image);
        return image;
    }

    private static bool Red(Vec4b p) => p.Item0 >= 145 && p.Item0 - p.Item1 >= 90 && p.Item0 - p.Item2 >= 63;
    private Component[] CyanSilhouette(Mat frame, Rect region, int rows, int minimum) =>
        HasCyan(frame, new(region.X, region.Y, region.Width, rows), minimum)
            ? Components(frame, region, BlueOrSilver, spriteClose) : [];

    private static bool HasCyan(Mat frame, Rect region, int minimum) =>
        WeekendVision.Share(frame, region, Cyan, step: 1) >= minimum / (double)(region.Width * region.Height);

    private static bool Cyan(Vec4b p) =>
        p.Item2 >= 140 && p.Item1 >= 135 && p.Item1 - p.Item0 >= 20 && p.Item2 - p.Item0 >= 24 && p.Item2 - p.Item1 <= 80;

    private static bool BlueOrSilver(Vec4b p) => Cyan(p) ||
        (p.Item0 >= 155 && p.Item1 >= 170 && p.Item2 >= 175 && p.Item2 - p.Item0 <= 94 && p.Item1 - p.Item0 <= 68 && p.Item0 - p.Item1 <= 45);

    private readonly record struct Component(int X, int Y, int Width, int Height, int Area)
    {
        public int Center => X + Width / 2;
        public int Bottom => Y + Height;
        public Rect In(Rect region) => new(region.X + X, region.Y + Y, Width, Height);
    }

    public void Dispose()
    {
        foreach (Mat image in new[] { gray, thumbnail, mask, glyph, scores, labels, stats, centroids, close, spriteClose, down, up, jump })
            image.Dispose();
    }
}
