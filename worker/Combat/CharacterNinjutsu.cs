using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class CharacterNinjutsu : IDisposable
{
    private enum Ninja { Unknown, Weili, Hayabusa, Pepper, Blood }
    private const int Block = 2;
    private sealed class Primary(Mat[] icons)
    {
        internal readonly Mat[] Icons = icons;
        internal readonly TemplatePreview[] Previews = [.. icons.Select(icon => new TemplatePreview(icon, Block))];
    }
    private readonly Dictionary<Ninja, Primary> primary;
    private readonly Mat[] sword, upper, first, second;
    private readonly double upperReadyBrightness;
    private readonly BloodShadowLayout layout;
    private readonly Mat gray = new(), small = new(), scores = new(), preview = new();
    private Ninja ninja;
    private int taps, scanSlot;
    private long nextAction, unchargedSince, nextIdentification, bloodCastAt, hayabusaCastAt;
    private bool rearmed, searchPrepared, upperWentDark, bloodCornerSeen, bloodPrimaryPress;
    private Task<bool>? press;
    private NinjutsuRetry primaryRetry;
    private ScreenPoint? branch, castPrimary;
    private (ScreenPoint First, ScreenPoint Second)? pair;
    internal bool LowerPrimary => ninja == Ninja.Pepper;
    internal bool HasInput => press is not null || taps > 0;
    internal bool HasPendingPress => press is { IsCompleted: false };
    internal bool AwaitingBloodBranch(long now) =>
        ninja == Ninja.Blood && (taps > 0 || bloodPrimaryPress) && bloodCastAt > 0 &&
        now - bloodCastAt <= Qpc.Milliseconds(11_000);

    internal bool UsesHudFollowUp => ninja is Ninja.Unknown or Ninja.Hayabusa;

    internal bool IsPepper(Mat rgba, ScreenPoint point) => Identify(rgba, point, .85, 8, onlyPepper: true) == Ninja.Pepper;

    public CharacterNinjutsu(string assets, BloodShadowLayout layout)
    {
        this.layout = layout;
        primary = new()
        {
            [Ninja.Weili] = new(Load("weili", scales: true)),
            [Ninja.Hayabusa] = new(Load("hayabusa", scales: true)),
            [Ninja.Pepper] = new(Load("pepper", scales: true)),
            [Ninja.Blood] = new(Load("blood", scales: true))
        };
        sword = Load("weili-sword");
        upper = Load("pepper-upper");
        upperReadyBrightness = upper.Length == 0 ? 0 : Cv2.Mean(upper[0]).Val0 * .82;
        first = Load("blood-first");
        second = Load("blood-second");

        Mat[] Load(string name, bool scales = false)
        {
            string path = Path.Combine(assets, "abyss", "ninjutsu", name + ".png");
            if (!File.Exists(path)) return [];
            var icon = Cv2.ImRead(path, ImreadModes.Grayscale);
            if (icon.Empty()) { icon.Dispose(); return []; }
            if (!scales) return [icon];
            // Primary gauges change size between the corner, rope and relay layouts.
            return [icon, .. new[] { .70, .78, .89 }.Select(scale =>
                icon.Resize(default, scale, scale, InterpolationFlags.Linear))];
        }
    }

    private static readonly ScreenPoint[] GaugeCenters = [new(58, 65), new(78, 336), new(64, 220), new(69, 368)];

    internal void ObserveNinja(Mat rgba, long now)
    {
        if (ninja != Ninja.Unknown || now < nextIdentification) return;
        // Learn the icon before the charged frame flashes or the cast replaces the primary artwork.
        ninja = Identify(rgba, GaugeCenters[scanSlot], .91, 14);
        scanSlot = (scanSlot + 1) % GaugeCenters.Length;
        nextIdentification = now + Qpc.Milliseconds(160);
    }

    // The Blood Shadow icon relocates from its corner to the enlarged slot.
    // Use this change immediately; do not wait for the hint hand or ring color.
    internal ScreenPoint? ReadRelocatedPrimary(Mat rgba)
    {
        if (ninja != Ninja.Blood || press is not null || taps > 0 && !rearmed) return null;
        if (BloodAt(GaugeCenters[0], .91, 14) is not null)
        {
            bloodCornerSeen = true;
            return null;
        }
        return bloodCornerSeen ? BloodAt(GaugeCenters[1], .90, 9) : null;

        ScreenPoint? BloodAt(ScreenPoint slot, double threshold, int tolerance)
        {
            var area = Around(slot, 36);
            using var patch = new Mat(rgba, area);
            Cv2.CvtColor(patch, gray, ColorConversionCodes.RGBA2GRAY);
            TemplatePreview.Prepare(gray, preview, Block);
            return MatchPrimary(primary[Ninja.Blood], slot, area, threshold, tolerance, out var center) >= threshold
                ? center : null;
        }
    }

    private Ninja Identify(Mat rgba, ScreenPoint point, double best, int tolerance, bool onlyPepper = false)
    {
        var box = Around(point, 44);
        using var area = new Mat(rgba, box);
        Cv2.CvtColor(area, gray, ColorConversionCodes.RGBA2GRAY);
        TemplatePreview.Prepare(gray, preview, Block);
        double pepper = onlyPepper ? MatchPrimary(primary[Ninja.Pepper], point, box, best, tolerance, out _) : 0;
        if (onlyPepper && pepper <= best) return Ninja.Unknown;
        Ninja detected = Ninja.Unknown;
        foreach (var (character, icons) in primary)
        {
            double score = onlyPepper && character == Ninja.Pepper ? pepper :
                MatchPrimary(icons, point, box, best, tolerance, out _);
            if (score <= best) continue;
            detected = character;
            best = score;
        }
        return detected;
    }

    // Only a peak close to the gauge can be accepted. A plausible icon must
    // still win across *all* scales and positions, including off-center peaks.
    private double MatchPrimary(Primary group, ScreenPoint point, Rect box, double threshold, int tolerance,
        out ScreenPoint center)
    {
        for (int i = 0; i < group.Icons.Length; i++)
        {
            Mat icon = group.Icons[i];
            if (icon.Width > box.Width || icon.Height > box.Height) continue;
            var region = new Rect(point.X - box.X - icon.Width / 2 - tolerance, point.Y - box.Y - icon.Height / 2 - tolerance,
                icon.Width + 2 * tolerance, icon.Height + 2 * tolerance).Intersect(new(0, 0, box.Width, box.Height));
            if (!group.Previews[i].MayMatch(preview, region, scores, threshold)) continue;
            double best = Best(gray, group.Icons, out var winner);
            center = new(box.X + winner.X, box.Y + winner.Y);
            return Math.Abs(point.X - center.X) <= tolerance && Math.Abs(point.Y - center.Y) <= tolerance ? best : 0;
        }
        center = default;
        return 0;
    }

    // A true result reserves only the ninjutsu button. Weapons, links and cards still run this frame.
    public bool Update(GameScreen screen, Mat rgba, TouchLoop touch, ScreenPoint? ready, Action<string>? status = null,
        NinjutsuMode mode = NinjutsuMode.Abyss, int finger = 3, int hold = 20, bool relocatedReady = false,
        Action<Task<bool>>? submitted = null)
    {
        long now = screen.Frame.CapturedAt;
        if (press is { IsCompleted: false }) return true;
        if (press is not null)
        {
            if (press.IsCompletedSuccessfully && press.Result)
            {
                taps++;
                if (bloodPrimaryPress) bloodCornerSeen = false;
            }
            bloodPrimaryPress = false;
            press = null;
        }
        if (taps > 0 && ready is null)
        {
            primaryRetry.Interrupt();
            if (unchargedSince == 0) unchargedSince = now;
            rearmed |= now - unchargedSince >= Qpc.Milliseconds(550);
        }
        else unchargedSince = 0;
        if (now < nextAction || ninja == Ninja.Unknown && ready is null) return ninja != Ninja.Unknown;

        ScreenPoint? target = null;
        if (ready is { } charge && (taps == 0 || rearmed && (ninja != Ninja.Pepper || taps >= 4)))
        {
            Ninja current = ninja == Ninja.Unknown || taps > 0 ? Identify(rgba, charge, .85, 8) : ninja;
            if (current != Ninja.Unknown && (relocatedReady || ReadyRing(rgba, charge, mode, current)))
            {
                ninja = current;
                taps = 0;
                rearmed = false;
                pair = null;
                branch = null;
                castPrimary = charge;
                upperWentDark = false;
                target = charge;
            }
            else if (taps == 0) ninja = current;
        }
        if (ninja == Ninja.Unknown)
        {
            nextAction = now + Qpc.Milliseconds(95);
            return false;
        }
        if (target is null && taps > 0)
        {
            // Its lit feather/rune follow-ups use the shared HUD reader, not the character branch templates.
            if (ninja == Ninja.Hayabusa) return mode == NinjutsuMode.Abyss || ready is not null;
            if (ninja == Ninja.Pepper && taps >= 4) return true;
            searchPrepared = false;
            if (ninja == Ninja.Blood) target = BloodBranch(rgba);
            else if (ninja == Ninja.Pepper && taps == 3)
            {
                // The same art is visible while the second choice is still on-screen. Wait for it to spend.
                if (branch is { } upperButton && LocateReadyPepperUpper(rgba, upperButton) is null)
                    target = PepperPrimary(rgba, ready, mode);
            }
            else
            {
                var icon = ninja == Ninja.Pepper ? upper : sword;
                branch ??= Find(rgba, icon);
                if (branch is { } cached)
                {
                    if (ninja == Ninja.Pepper)
                    {
                        var lit = LocateReadyPepperUpper(rgba, cached);
                        if (lit is null) upperWentDark |= taps == 2;
                        else if (taps != 2 || upperWentDark) target = lit;
                    }
                    else if (At(rgba, cached, icon)) target = cached;
                }
            }
        }
        // A real branch always wins. If no branch has appeared and this exact
        // primary is still charged after delivery, retry without counting a stage.
        bool retry = target is null && taps == 1 && !rearmed && branch is null && pair is null &&
            ready is { } same && primaryRetry.Confirmed(rgba, same, now) && Identify(rgba, same, .85, 8) == ninja;
        if (retry) target = ready;
        if (target is not { } point || mode == NinjutsuMode.Brawl && point.X <= 145 &&
            (point.Y is >= 111 and < 280 || BattleNinjutsuReader.IsSealed(rgba, point)))
        {
            nextAction = now + Qpc.Milliseconds(95);
            return true;
        }
        if (BattleNinjutsu.Submit(screen, touch, point, finger, hold) is { } receipt)
        {
            if (retry) taps = 0;
            if (taps == 0) primaryRetry.Submitted(point, now, retry, hasBranches: true);
            press = receipt;
            submitted?.Invoke(receipt);
            bloodPrimaryPress = ninja == Ninja.Blood && taps == 0;
            if (bloodPrimaryPress) bloodCastAt = now;
            if (ninja == Ninja.Hayabusa && taps == 0) hayabusaCastAt = now;
            nextAction = now + Qpc.Milliseconds(165);
            string activity = mode == NinjutsuMode.Abyss ? "家族深渊" : mode == NinjutsuMode.Brawl ? "忍界乱斗" : "";
            if (ninja == Ninja.Pepper && taps == 3) status?.Invoke($"{activity}已提交双椒忍术收尾 ({point.X},{point.Y})。");
            else if (taps < 3) status?.Invoke($"{activity}已提交{ninja switch { Ninja.Weili => "卫鲤", Ninja.Hayabusa => "隼白",
                Ninja.Pepper => "双椒", _ => "血影" }}{(taps == 0 ? "忍术" : "分招")} ({point.X},{point.Y})。");
        }
        return true;
    }

    private bool ReadyRing(Mat rgba, ScreenPoint point, NinjutsuMode mode, Ninja current)
    {
        // The reader already validated charge, including pure white and short
        // gold arcs. Only the persistent Hayabusa burst can mimic a new primary.
        if (current != Ninja.Hayabusa) return true;
        if (taps > 0 && current == ninja && Qpc.Now - hayabusaCastAt <= Qpc.Milliseconds(12_000))
            return NinjutsuGauge.HasGold(rgba, point) ||
                mode != NinjutsuMode.Abyss && BattleNinjutsuReader.HasCharge(rgba, point, point.Y > 280 ? 54 : 48);
        if (point.Y < 280) return true;
        // During its cut-in the central portrait is blown out white, even if
        // the new session did not see the preceding cast.
        return WeekendVision.Share(rgba, new Rect(point.X - 25, point.Y - 25, 50, 50),
            NinjutsuGauge.White, step: 3) < .40;
    }

    private ScreenPoint? PepperPrimary(Mat rgba, ScreenPoint? ready, NinjutsuMode mode)
    {
        var icons = primary[Ninja.Pepper];
        if (Probe(ready) is { } charged) return charged;
        if (Probe(castPrimary) is { } original) return original;
        foreach (var point in GaugeCenters)
            if ((mode != NinjutsuMode.Brawl || point.Y != 220) && Probe(point) is { } relocated) return relocated;
        return null;

        ScreenPoint? Probe(ScreenPoint? point)
        {
            if (point is not { } p) return null;
            var bounds = Around(p, 40);
            using var area = new Mat(rgba, bounds);
            Cv2.CvtColor(area, gray, ColorConversionCodes.RGBA2GRAY);
            TemplatePreview.Prepare(gray, preview, Block);
            return MatchPrimary(icons, p, bounds, .85, 15, out var center) >= .85 ? center : null;
        }
    }

    internal ScreenPoint? LocateReadyPepperUpper(Mat rgba, ScreenPoint previous)
    {
        if (upper.Length == 0) return null;
        // During the first animation the upper choice can move a few pixels.
        // Confirm the artwork locally, then measure brightness at its matched center.
        var icon = upper[0];
        var box = Around(previous, Math.Max(icon.Width, icon.Height) / 2 + 12);
        using var patch = new Mat(rgba, box);
        using var local = patch.CvtColor(ColorConversionCodes.RGBA2GRAY);
        if (Best(local, upper, out var center) < .86) return null;
        var match = new ScreenPoint(box.X + center.X, box.Y + center.Y);
        if (Math.Abs(match.X - previous.X) > 12 || Math.Abs(match.Y - previous.Y) > 12) return null;
        using var artwork = new Mat(local, new Rect(center.X - icon.Width / 2, center.Y - icon.Height / 2,
            icon.Width, icon.Height));
        // Cooling artwork can still match the shape, so do not rearm on shape alone.
        return Cv2.Mean(artwork).Val0 >= upperReadyBrightness ? match : null;
    }

    private ScreenPoint? BloodBranch(Mat rgba)
    {
        // Blade highlights animate. At stored positions the cooldown number and missing HUD score below .60.
        const double knownButtonScore = .74;
        if (pair is null)
        {
            foreach (var saved in layout.Known)
                if (At(rgba, saved.First, first, knownButtonScore) && At(rgba, saved.Second, second, knownButtonScore))
                {
                    pair = saved;
                    break;
                }
            if (pair is null)
            {
                var a = Find(rgba, first);
                if (a is null || Find(rgba, second) is not { } b ||
                    Math.Abs(a.Value.X - b.X) + Math.Abs(a.Value.Y - b.Y) < 32) return null;
                pair = (a.Value, b);
                layout.Remember(a.Value, b);
            }
        }
        var buttons = pair.Value;
        bool useFirst = (taps & 1) != 0;
        var target = useFirst ? buttons.First : buttons.Second;
        return At(rgba, target, useFirst ? first : second, knownButtonScore) ? target : null;
    }

    private ScreenPoint? Find(Mat rgba, Mat[] icons)
    {
        if (icons.Length == 0) return null;
        // Find a candidate at half size, then confirm its artwork and center in the original frame.
        if (!searchPrepared)
        {
            Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
            Cv2.Resize(gray, small, default, .5, .5, InterpolationFlags.Area);
            searchPrepared = true;
        }
        using var icon = icons[0].Resize(default, .5, .5, InterpolationFlags.Area);
        Cv2.MatchTemplate(small, icon, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double coarse, out _, out var at);
        if (coarse < .55) return null;
        var center = new ScreenPoint(2 * at.X + icons[0].Width / 2, 2 * at.Y + icons[0].Height / 2);
        var bounds = Around(center, Math.Max(icons[0].Width, icons[0].Height) / 2 + 5);
        using var area = new Mat(gray, bounds);
        return Best(area, icons, out var local) >= .86 ? new(bounds.X + local.X, bounds.Y + local.Y) : null;
    }

    private bool At(Mat rgba, ScreenPoint point, Mat[] icons, double threshold = .86)
    {
        if (icons.Length == 0) return false;
        using var area = new Mat(rgba, Around(point, Math.Max(icons[0].Width, icons[0].Height) / 2 + 3));
        using var local = area.CvtColor(ColorConversionCodes.RGBA2GRAY);
        return Best(local, icons, out _) >= threshold;
    }

    private double Best(Mat area, Mat[] icons, out ScreenPoint center)
    {
        center = default;
        double best = 0;
        foreach (var icon in icons)
        {
            if (icon.Width > area.Width || icon.Height > area.Height) continue;
            Cv2.MatchTemplate(area, icon, scores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(scores, out _, out double score, out _, out var at);
            if (score <= best) continue;
            best = score;
            center = new(at.X + icon.Width / 2, at.Y + icon.Height / 2);
        }
        return best;
    }

    private static Rect Around(ScreenPoint p, int radius) => new Rect(p.X - radius, p.Y - radius,
        2 * radius + 1, 2 * radius + 1).Intersect(new(0, 0, FrameLoop.Width, FrameLoop.Height));

    public void Reset()
    {
        ninja = Ninja.Unknown;
        bloodCornerSeen = bloodPrimaryPress = false;
        taps = scanSlot = 0;
        primaryRetry = default;
        press = null;
        pair = null;
        branch = castPrimary = null;
        rearmed = upperWentDark = false;
        nextAction = unchargedSince = nextIdentification = bloodCastAt = hayabusaCastAt = 0;
    }

    public void Dispose()
    {
        foreach (var projection in primary.Values.SelectMany(group => group.Previews)) projection.Dispose();
        foreach (var icon in primary.Values.SelectMany(group => group.Icons).Concat(sword).Concat(upper).Concat(first).Concat(second))
            icon.Dispose();
        preview.Dispose();
        gray.Dispose();
        small.Dispose();
        scores.Dispose();
    }
}
