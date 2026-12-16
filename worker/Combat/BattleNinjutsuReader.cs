using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class BattleNinjutsuReader : IDisposable
{
    private readonly Mat skill, redSkill;
    private readonly Mat? expandedReadyHand, expandedOwl, purpleChain;
    private readonly Mat upperSkill = new(), compactUpperSkill = new(), chainSkill = new();
    private readonly Mat gray = new(), owlGray = new(), scores = new();
    private readonly Mat small = new(), handSmall = new();
    private readonly TemplatePreview lowerPreview, upperPreview, compactPreview, chainPreview, movedPreview;
    private readonly TemplatePreview? handPreview;
    private const int Block = 2, LocalBlock = 3;
    private readonly Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu;
    private static readonly Rect LowerBounds = new(8, 282, 144, 145), UpperBounds = new(4, 3, 140, 123);
    private static readonly Rect ChainBounds = new(6, 250, 170, 190);
    private readonly Rect hudBounds;
    private readonly GaugeCandidates gauges;

    public BattleNinjutsuReader(string assets, Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu = null)
        : this(assets, expandedReadyPrompt: false, alternateNinjutsu) { }

    internal BattleNinjutsuReader(string assets, bool expandedReadyPrompt, Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu = null)
    {
        this.alternateNinjutsu = alternateNinjutsu;
        skill = Read("ninjutsu-icon");
        Cv2.Resize(skill, upperSkill, default, .89, .89, InterpolationFlags.Area);
        Cv2.Resize(skill, compactUpperSkill, default, .78, .78, InterpolationFlags.Area);
        Cv2.Resize(skill, chainSkill, default, 1.11, 1.11, InterpolationFlags.Linear);
        lowerPreview = new(skill, Block);
        upperPreview = new(upperSkill, Block);
        compactPreview = new(compactUpperSkill, Block);
        chainPreview = new(chainSkill, Block);
        movedPreview = new(chainSkill, LocalBlock);
        redSkill = Read("xumi/red-ninjutsu");
        if (expandedReadyPrompt)
        {
            using var original = Read("ninjutsu-hand");
            expandedReadyHand = original.Resize(default, 1.05, 1.05, InterpolationFlags.Linear);
            handPreview = new(expandedReadyHand, LocalBlock);
        }
        hudBounds = new(0, 0, expandedReadyPrompt ? 200 : 176, expandedReadyPrompt ? 490 : 440);
        gauges = new GaugeCandidates(Arc, UpperBounds, compactUpperSkill, LowerBounds, skill,
            HandBounds, expandedReadyHand, ChainBounds, chainSkill, FeatherCenters);
        if (File.Exists(Path.Combine(assets, "ninjutsu-owl-expanded.png")))
            expandedOwl = Read("ninjutsu-owl-expanded");
        if (File.Exists(Path.Combine(assets, "ninjutsu-purple-chain.png")))
            purpleChain = Read("ninjutsu-purple-chain");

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
            using var hud = new Mat(rgba, hudBounds);
            Cv2.CvtColor(hud, gray, ColorConversionCodes.RGBA2GRAY);
            frameGray = gray;
        }
        var state = Read(rgba, frameGray, onRope, allowWhiteCharge, needVisibility: false);
        return (state.Ready, state.FollowUp);
    }

    internal (bool Visible, ScreenPoint? Ready, ScreenPoint? FollowUp) Read(Mat rgba, Mat gray, bool onRope,
        bool allowWhiteCharge = false) => Read(rgba, gray, onRope, allowWhiteCharge, needVisibility: true);

    private (bool Visible, ScreenPoint? Ready, ScreenPoint? FollowUp) Read(Mat rgba, Mat gray, bool onRope,
        bool allowWhiteCharge, bool needVisibility)
    {
        Rect redBounds = new(28, 39, 56, 46);
        if (Fraction(rgba, redBounds, static p => p.Item0 >= 120 && p.Item0 - p.Item1 >= 45 && p.Item0 - p.Item2 >= 45) >= .4)
        {
            using var patch = new Mat(gray, redBounds);
            if (Match(patch, redSkill, out Point at) >= .94)
            {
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
        if (ReadPurpleChain(rgba) is { } purple) return (true, null, purple);
        // The bounty scene reader also needs uncharged but visible icons. Button-only
        // callers can reject a HUD missing all three kinds of color evidence.
        if (!needVisibility && !MayHaveBlueArt(rgba) && !gauges.MayHaveButton(rgba)) return default;
        var expanded = ReadExpandedButton(rgba);
        if (expanded.FollowUp.HasValue && expandedReadyHand is not null)
        {
            // Both a gold arc and the instruction hand obscure white samples.
            // Confirm a full primary before interpreting the gaps as a running timer.
            var center = new ScreenPoint(82, 338);
            if (AbyssVision.IsFullFamilyGauge(rgba, center.X, center.Y, 64) && AbyssVision.FamilyGaugeHasGold(rgba, center))
                return (true, center, null);
            if (ReadExpandedReadyPrompt(rgba, gray) is { } ready) return (true, ready, null);
        }
        if (expanded.Visible) return expanded;
        // Only the left HUD participates, including when callers supply a full gray frame.
        using var hud = new Mat(gray, hudBounds);
        TemplatePreview.Prepare(hud, small, Block);
        var primary = BlueSkill(onRope);
        if (!primary.Visible) primary = BlueSkill(!onRope);
        if (primary.Ready is not null) return (true, primary.Ready, null);
        if (ReadExpandedReadyPrompt(rgba, gray) is { } prompted) return (true, prompted, null);
        // The first cast moves and enlarges the button. Each lit feather beside it is a remaining charge.
        if (chainPreview.MayMatch(small, ChainBounds, scores, .74))
        {
            using var chainArea = new Mat(gray, ChainBounds);
            if (Match(chainArea, chainSkill, out Point at) < .74) return (primary.Visible, null, null);
            var center = new ScreenPoint(ChainBounds.X + at.X + chainSkill.Width / 2, ChainBounds.Y + at.Y + chainSkill.Height / 2);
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
            Rect bounds = lower ? LowerBounds : UpperBounds;
            Mat template = lower ? skill : upperSkill;
            using var patch = new Mat(gray, bounds);
            if (!(lower ? lowerPreview : upperPreview).MayMatch(small, bounds, scores, .72) ||
                Match(patch, template, out Point at) < .72)
            {
                if (lower || !compactPreview.MayMatch(small, bounds, scores, .88) ||
                    Match(patch, compactUpperSkill, out at) < .88) return default;
                template = compactUpperSkill;
            }
            var center = new ScreenPoint(bounds.X + at.X + template.Width / 2, bounds.Y + at.Y + template.Height / 2);
            // The blue glyph stays visible after casting. Its gold outer arc disappears as the cast starts.
            return (true, HasCharge(rgba, center, lower ? 54 : 48, allowWhiteCharge) ? center : null);
        }
    }

    // Same-button continuations use the existing follow-up path. Only the visible
    // cue differs: the purple armor pips must be lit next to the actual main icon.
    internal ScreenPoint? ReadPurpleChain(Mat rgba)
    {
        if (purpleChain is null) return null;
        int lit = 0;
        foreach (var pip in PurplePips)
        {
            var box = new Rect(pip.X - 7, pip.Y - 7, 15, 15);
            if (Fraction(rgba, box, static p => p.Item0 > 160 && p.Item2 > 155 &&
                    p.Item0 - p.Item1 > 18 && p.Item2 - p.Item1 > 20) >= .06)
                lit++;
        }
        if (lit < 2) return null;
        var area = new Rect(37, 283, 96, 112);
        using var patch = new Mat(rgba, area);
        Cv2.CvtColor(patch, owlGray, ColorConversionCodes.RGBA2GRAY);
        if (Match(owlGray, purpleChain, out Point at) < .82) return null;
        var point = new ScreenPoint(area.X + at.X + purpleChain.Width / 2,
            area.Y + at.Y + purpleChain.Height / 2);
        return Math.Abs(point.X - 82) <= 8 && Math.Abs(point.Y - 338) <= 8 ? point : null;
    }

    private static readonly Point[] PurplePips = [new(175, 326), new(174, 359), new(160, 388), new(132, 410)];

    // Expanded layout: a charged button and an active combo use the same
    // visual anchor. Read the button and its bounded timer, not neighboring art.
    internal (bool Visible, ScreenPoint? Ready, ScreenPoint? FollowUp) ReadExpandedButton(Mat rgba)
    {
        if (expandedOwl is null) return default;
        var expected = new ScreenPoint(82, 338);
        int lit = 0;
        foreach (var ray in Arc)
        {
            for (int r = 59; r <= 67; r += 2)
            {
                var pixel = rgba.At<Vec4b>(expected.Y + ray.Y * r / 100, expected.X + ray.X * r / 100);
                int low = WeekendVision.Minimum(pixel);
                if (low < 195 || WeekendVision.Maximum(pixel) - low > 50) continue;
                lit++;
                break;
            }
        }
        if (lit < 6) return default;
        var bounds = new Rect(45, 300, 75, 76);
        using var patch = new Mat(rgba, bounds);
        Cv2.CvtColor(patch, owlGray, ColorConversionCodes.RGBA2GRAY);
        double score = Match(owlGray, expandedOwl, out Point at);
        if (score < .50) return default;
        var point = new ScreenPoint(bounds.X + at.X + expandedOwl.Width / 2,
            bounds.Y + at.Y + expandedOwl.Height / 2);
        if (Math.Abs(point.X - expected.X) > 7 || Math.Abs(point.Y - expected.Y) > 7) return default;

        if (!HasBlueArt(rgba, point)) return (true, null, null);
        if (lit >= 31) return (true, score >= .91 ? point : null, null);
        return (true, null, point);
    }

    // Some blue gauges retain a full white-looking arc during the continuation.
    // A recent cast plus a bright, positively matched button that moved up and
    // expanded is enough; the neighboring feather artwork is not required.
    internal ScreenPoint? ReadMovedBlueContinuation(Mat rgba)
    {
        if (!MayHaveBlueArt(rgba)) return null;
        var bounds = new Rect(15, 269, 134, 141);
        using var patch = new Mat(rgba, bounds);
        Cv2.CvtColor(patch, owlGray, ColorConversionCodes.RGBA2GRAY);
        TemplatePreview.Prepare(owlGray, small, LocalBlock);
        // Only the preview can be restricted to a centered candidate: the full
        // match must still reject a stronger peak outside the center tolerance.
        var centers = new Rect(84 - 7 - bounds.X - chainSkill.Width / 2, 342 - 8 - bounds.Y - chainSkill.Height / 2,
            chainSkill.Width + 14, chainSkill.Height + 16).Intersect(new(0, 0, bounds.Width, bounds.Height));
        if (!movedPreview.MayMatch(small, centers, scores, .90) ||
            Match(owlGray, chainSkill, out Point at) < .90) return null;
        var point = new ScreenPoint(bounds.X + at.X + chainSkill.Width / 2,
            bounds.Y + at.Y + chainSkill.Height / 2);
        if (Math.Abs(point.X - 84) > 7 || Math.Abs(point.Y - 342) > 8) return null;
        return HasBlueArt(rgba, point) ? point : null;
    }

    private static bool HasBlueArt(Mat rgba, ScreenPoint point) =>
        Fraction(rgba, new Rect(point.X - 25, point.Y - 26, 52, 53), Blue) >= .18;

    // Union of the 52 x 53 patches at every allowed expanded/moved center.
    private static unsafe bool MayHaveBlueArt(Mat rgba)
    {
        if (rgba.Width < 118 || rgba.Height < 377 || rgba.Type() != MatType.CV_8UC4) return true;
        int count = 0;
        for (int y = 305; y < 377; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y);
            for (int x = 50; x < 118; x++)
                if (Blue(row[x])) count++;
            if (count >= .18 * 52 * 53) return true;
        }
        return false;
    }

    private static bool Blue(Vec4b p) => p.Item2 > 175 && p.Item1 > 105 && p.Item2 - p.Item0 > 40;

    private static readonly Rect HandBounds = new(68, 365, 129, 125);

    private ScreenPoint? ReadExpandedReadyPrompt(Mat rgba, Mat gray)
    {
        if (expandedReadyHand is null || handPreview is null) return null;
        // The hand points at the enlarged gauge, independent of the character art.
        // Both the hand and a charged arc are required; a charging icon or cast
        // animation with a white ring alone is not a new cast.
        using var area = new Mat(gray, HandBounds);
        TemplatePreview.Prepare(area, handSmall, LocalBlock);
        if (!handPreview.MayMatch(handSmall, new(0, 0, area.Width, area.Height), scores, .76) ||
            Match(area, expandedReadyHand, out Point at) < .76) return null;
        var gauge = new ScreenPoint(HandBounds.X + at.X - 6, HandBounds.Y + at.Y - 48);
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

    internal static unsafe bool HasCharge(Mat rgba, ScreenPoint center, int radius, bool allowWhiteCharge = false)
    {
        int width = rgba.Width, height = rgba.Height;
        long stride = rgba.Step();
        byte* data = (byte*)rgba.Data;
        int gold = 0, lit = 0, missing = 0;
        foreach (var ray in Arc)
        {
            bool illuminated = false;
            for (int r = radius - 5; r <= radius + 5; r += 2)
            {
                int x = center.X + ray.X * r / 100, y = center.Y + ray.Y * r / 100;
                if ((uint)x >= width || (uint)y >= height) continue;
                var pixel = ((Vec4b*)(data + y * stride))[x];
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
            else if (++missing > Arc.Length - 28) break;
        }
        GC.KeepAlive(rgba);
        return gold >= 8 && lit >= 28 || allowWhiteCharge && lit >= 31;
    }

    internal static unsafe bool HasBoundedCharge(Mat rgba, ScreenPoint center, int radius, bool allowWhiteCharge)
    {
        if (!HasCharge(rgba, center, radius, allowWhiteCharge)) return false;
        int width = rgba.Width, height = rgba.Height;
        long stride = rgba.Step();
        byte* data = (byte*)rgba.Data;
        int outlined = 0;
        foreach (var ray in Arc)
            if (Dark(ray, radius - 14, radius - 5) && Dark(ray, radius + 6, radius + 13)) outlined++;
        GC.KeepAlive(rgba);
        return outlined >= 27;

        bool Dark(Point ray, int from, int to)
        {
            for (int r = from; r <= to; r++)
            {
                int x = center.X + ray.X * r / 100, y = center.Y + ray.Y * r / 100;
                if ((uint)x < width && (uint)y < height && WeekendVision.Maximum(((Vec4b*)(data + y * stride))[x]) < 65)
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

    private double Match(Mat patch, Mat template, out Point at)
    {
        Cv2.MatchTemplate(patch, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double value, out _, out at);
        return double.IsFinite(value) ? value : 0;
    }

    public void Dispose()
    {
        expandedReadyHand?.Dispose();
        handPreview?.Dispose();
        lowerPreview.Dispose();
        upperPreview.Dispose();
        compactPreview.Dispose();
        chainPreview.Dispose();
        movedPreview.Dispose();
        handSmall.Dispose();
        small.Dispose();
        expandedOwl?.Dispose();
        purpleChain?.Dispose();
        foreach (var image in new[] { skill, redSkill, upperSkill, compactUpperSkill, chainSkill, gray, owlGray, scores })
            image.Dispose();
    }
}
