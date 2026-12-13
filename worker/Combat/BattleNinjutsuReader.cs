using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class BattleNinjutsuReader : IDisposable
{
    private readonly Mat skill, redSkill;
    private readonly Mat? expandedReadyHand, expandedOwl, cornerOwl;
    private readonly Mat upperSkill = new(), compactUpperSkill = new(), chainSkill = new();
    private readonly Mat gray = new(), scores = new();
    private readonly Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu;

    public BattleNinjutsuReader(string assets, Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu = null)
        : this(assets, expandedReadyPrompt: false, alternateNinjutsu) { }

    internal BattleNinjutsuReader(string assets, bool expandedReadyPrompt, Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu = null)
    {
        this.alternateNinjutsu = alternateNinjutsu;
        skill = Read("ninjutsu-icon");
        Cv2.Resize(skill, upperSkill, default, .89, .89, InterpolationFlags.Area);
        Cv2.Resize(skill, compactUpperSkill, default, .78, .78, InterpolationFlags.Area);
        Cv2.Resize(skill, chainSkill, default, 1.11, 1.11, InterpolationFlags.Linear);
        redSkill = Read("xumi/red-ninjutsu");
        if (expandedReadyPrompt)
        {
            using var hand = Read("ninjutsu-hand");
            expandedReadyHand = hand.Resize(default, 1.05, 1.05, InterpolationFlags.Linear);
            if (File.Exists(Path.Combine(assets, "ninjutsu-owl-expanded.png")))
            {
                expandedOwl = Read("ninjutsu-owl-expanded");
                cornerOwl = expandedOwl.Resize(default, .80, .80, InterpolationFlags.Area);
            }
        }

        Mat Read(string name)
        {
            var image = Cv2.ImRead(Path.Combine(assets, name + ".png"), ImreadModes.Grayscale);
            if (!image.Empty()) return image;
            image.Dispose();
            throw new FileNotFoundException($"缺少战斗忍术模板 {name}。");
        }
    }

    internal (ScreenPoint? Ready, ScreenPoint? FollowUp) ReadButtons(Mat rgba, bool onRope,
        bool allowWhiteCharge = false, Mat? frameGray = null)
    {
        if (frameGray is null)
        {
            // All primary and follow-up templates are in the left HUD.
            using var hud = new Mat(rgba, new Rect(0, 0, expandedReadyHand is null ? 176 : 200, expandedReadyHand is null ? 440 : 490));
            Cv2.CvtColor(hud, gray, ColorConversionCodes.RGBA2GRAY);
            frameGray = gray;
        }
        var state = Read(rgba, frameGray, onRope, allowWhiteCharge);
        return (state.Ready, state.FollowUp);
    }

    internal (bool Visible, ScreenPoint? Ready, ScreenPoint? FollowUp) Read(Mat rgba, Mat gray, bool onRope, bool allowWhiteCharge = false)
    {
        Rect redBounds = new(28, 39, 56, 46);
        if (Fraction(rgba, redBounds, static p => p.Item0 >= 120 && p.Item0 - p.Item1 >= 45 && p.Item0 - p.Item2 >= 45) >= .4)
        {
            using var patch = new Mat(gray, redBounds);
            if (Match(patch, redSkill) >= .94)
            {
                Cv2.MinMaxLoc(scores, out _, out _, out _, out Point at);
                using var candidate = new Mat(patch, new Rect(at, redSkill.Size()));
                if (Cv2.Norm(candidate, redSkill, NormTypes.L1) / redSkill.Total() <= 28)
                    return (true, new(55, 60), null);
            }
        }
        if (alternateNinjutsu is not null)
        {
            var point = alternateNinjutsu(rgba, gray);
            return (point.HasValue, point, null);
        }
        var primary = BlueSkill(onRope);
        if (!primary.Visible) primary = BlueSkill(!onRope);
        if (primary.Ready is not null) return (true, primary.Ready, null);
        if (ReadExpandedReadyPrompt(rgba, gray) is { } prompted) return (true, prompted, null);
        // The first cast moves and enlarges the button. Each lit feather beside it is a remaining charge.
        using var chainArea = new Mat(gray, new Rect(6, 250, 170, 190));
        if (Match(chainArea, chainSkill) >= .74)
        {
            Cv2.MinMaxLoc(scores, out _, out _, out _, out Point at);
            var center = new ScreenPoint(6 + at.X + chainSkill.Width / 2, 250 + at.Y + chainSkill.Height / 2);
            foreach (var feather in FeatherCenters)
            {
                var core = new Rect(center.X + feather.X - 5, center.Y + feather.Y - 5, 11, 11);
                if (Fraction(rgba, core, static p => p.Item2 > 180 && p.Item1 > 135 &&
                    p.Item2 > p.Item0 + 30 && p.Item1 > p.Item0 + 9) >= .39)
                    return (true, null, center);
            }
        }
        return (primary.Visible, null, null);

        (bool Visible, ScreenPoint? Ready) BlueSkill(bool lower)
        {
            Rect bounds = lower ? new(8, 282, 144, 145) : new(4, 3, 140, 123);
            Mat template = lower ? skill : upperSkill;
            using var patch = new Mat(gray, bounds);
            if (Match(patch, template) < .72)
            {
                if (lower || Match(patch, compactUpperSkill) < .88) return default;
                template = compactUpperSkill;
            }
            Cv2.MinMaxLoc(scores, out _, out _, out _, out Point at);
            var center = new ScreenPoint(bounds.X + at.X + template.Width / 2, bounds.Y + at.Y + template.Height / 2);
            // The blue glyph stays visible after casting. Its gold outer arc disappears as the cast starts.
            return (true, HasCharge(rgba, center, lower ? 54 : 48, allowWhiteCharge) ? center : null);
        }
    }

    internal ScreenPoint? ReadExpandedOwl(Mat rgba)
    {
        var center = new ScreenPoint(82, 338);
        // The relocated owl has a complete ring before the intermittent hint hand.
        if (expandedOwl is null || !HasCharge(rgba, center, 63, allowWhiteCharge: true)) return null;
        return MatchOwl(rgba, new Rect(45, 300, 75, 76), expandedOwl, center);
    }

    internal bool OwlHasReturnedToCorner(Mat rgba) => cornerOwl is not null &&
        MatchOwl(rgba, new Rect(30, 39, 56, 52), cornerOwl, new(63, 66)) is not null;

    private ScreenPoint? MatchOwl(Mat rgba, Rect bounds, Mat template, ScreenPoint expected)
    {
        using var patch = new Mat(rgba, bounds);
        Cv2.CvtColor(patch, gray, ColorConversionCodes.RGBA2GRAY);
        if (Match(gray, template) < .91) return null;
        Cv2.MinMaxLoc(scores, out _, out _, out _, out Point at);
        var center = new ScreenPoint(bounds.X + at.X + template.Width / 2, bounds.Y + at.Y + template.Height / 2);
        return Math.Abs(center.X - expected.X) <= 7 && Math.Abs(center.Y - expected.Y) <= 7 ? center : null;
    }

    private ScreenPoint? ReadExpandedReadyPrompt(Mat rgba, Mat gray)
    {
        if (expandedReadyHand is null) return null;
        // The hand points at the enlarged gauge, independent of the character art.
        // Both the hand and a charged arc are required; a charging icon or cast
        // animation with a white ring alone is not a new cast.
        var bounds = new Rect(68, 365, 129, 125);
        using var area = new Mat(gray, bounds);
        if (Match(area, expandedReadyHand) < .76) return null;
        Cv2.MinMaxLoc(scores, out _, out _, out _, out Point hand);
        var gauge = new ScreenPoint(bounds.X + hand.X - 6, bounds.Y + hand.Y - 48);
        return HasCharge(rgba, gauge, 58, allowWhiteCharge: true) ||
            HasCharge(rgba, gauge, 63, allowWhiteCharge: true) ? gauge : null;
    }

    private static readonly Point[] FeatherCenters = [new(84, -45), new(93, -18), new(87, 16), new(69, 47)];

    internal static bool IsSealed(Mat rgba, ScreenPoint point)
    {
        var bounds = new Rect(point.X - 19, point.Y - 19, 38, 38).Intersect(new(0, 0, rgba.Width, rgba.Height));
        return WeekendVision.Share(rgba, bounds, static p =>
            p.Item2 >= 130 && p.Item0 >= 100 && p.Item0 - p.Item1 >= 28 && p.Item2 - p.Item1 >= 30, step: 2) >= .19;
    }

    internal static bool HasBrawlBlueCharge(Mat rgba, ScreenPoint point)
    {
        // Confirm the blue artwork and the charge arc, not the bright artwork alone.
        // Only the upper button can have its arc covered by the wallet.
        if (Fraction(rgba, new(point.X - 22, point.Y - 22, 44, 44), static p =>
            p.Item2 >= 175 && p.Item2 - p.Item0 >= 65 && p.Item1 - p.Item0 >= 35) < .42)
            return false;
        int visible = 0, white = 0;
        foreach (Point ray in WalletArc)
        {
            if (point.Y <= 110 && point.X + ray.X / 2 >= 70 && point.Y + ray.Y / 2 <= 43) continue;
            visible++;
            for (int radius = 46; radius <= 54; radius++)
            {
                int x = point.X + (int)Math.Round(ray.X * radius / 100.0);
                int y = point.Y + (int)Math.Round(ray.Y * radius / 100.0);
                Vec4b pixel = rgba.At<Vec4b>(y, x);
                int low = WeekendVision.Minimum(pixel);
                if (low <= 195 || WeekendVision.Maximum(pixel) - low >= 50) continue;
                white++;
                break;
            }
        }
        return white >= visible - (point.Y <= 110 ? 3 : 7);
    }

    private static readonly Point[] WalletArc = Enumerable.Range(0, 48)
        .Select(i => new Point((int)Math.Round(100 * Math.Cos(i * Math.Tau / 48)),
            (int)Math.Round(100 * Math.Sin(i * Math.Tau / 48)))).ToArray();

    private static readonly Point[] Arc = Enumerable.Range(0, 32)
        .Select(i => new Point((int)Math.Round(100 * Math.Cos(i * Math.Tau / 32)),
            (int)Math.Round(100 * Math.Sin(i * Math.Tau / 32)))).ToArray();

    internal static bool HasCharge(Mat rgba, ScreenPoint center, int radius, bool allowWhiteCharge = false)
    {
        int gold = 0, lit = 0;
        foreach (var ray in Arc)
        {
            bool illuminated = false;
            for (int r = radius - 5; r <= radius + 5; r += 2)
            {
                int x = center.X + ray.X * r / 100, y = center.Y + ray.Y * r / 100;
                if ((uint)x >= rgba.Width || (uint)y >= rgba.Height) continue;
                var pixel = rgba.At<Vec4b>(y, x);
                if (pixel.Item0 >= 155 && pixel.Item1 >= 95 && pixel.Item1 <= pixel.Item0 - 8 && pixel.Item2 <= pixel.Item1 - 62)
                {
                    gold++;
                    illuminated = true;
                    break;
                }
                int low = WeekendVision.Minimum(pixel);
                illuminated |= low >= 195 && WeekendVision.Maximum(pixel) - low <= 50;
            }
            if (illuminated) lit++;
        }
        return gold >= 8 && lit >= 28 || allowWhiteCharge && lit >= 31;
    }

    internal static bool HasBoundedCharge(Mat rgba, ScreenPoint center, int radius, bool allowWhiteCharge)
    {
        if (!HasCharge(rgba, center, radius, allowWhiteCharge)) return false;
        int outlined = 0;
        foreach (var ray in Arc)
            if (Dark(ray, radius - 14, radius - 5) && Dark(ray, radius + 6, radius + 13)) outlined++;
        return outlined >= 27;

        bool Dark(Point ray, int from, int to)
        {
            for (int r = from; r <= to; r++)
            {
                int x = center.X + ray.X * r / 100, y = center.Y + ray.Y * r / 100;
                if ((uint)x < rgba.Width && (uint)y < rgba.Height && WeekendVision.Maximum(rgba.At<Vec4b>(y, x)) < 65)
                    return true;
            }
            return false;
        }
    }

    private static unsafe double Fraction(Mat rgba, Rect bounds, Func<Vec4b, bool> match)
    {
        int count = 0;
        for (int y = bounds.Y; y < bounds.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y);
            for (int x = bounds.X; x < bounds.Right; x++)
                if (match(row[x])) count++;
        }
        return count / (double)(bounds.Width * bounds.Height);
    }

    private double Match(Mat patch, Mat template)
    {
        Cv2.MatchTemplate(patch, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double value);
        return double.IsFinite(value) ? value : 0;
    }

    public void Dispose()
    {
        expandedReadyHand?.Dispose();
        expandedOwl?.Dispose();
        cornerOwl?.Dispose();
        foreach (var image in new[] { skill, redSkill, upperSkill, compactUpperSkill, chainSkill, gray, scores })
            image.Dispose();
    }
}
