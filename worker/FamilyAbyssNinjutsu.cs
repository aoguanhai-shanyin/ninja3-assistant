using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyAbyssNinjutsu : IDisposable
{
    private enum Ninja { Unknown, Weili, Hayabusa, Pepper, Blood }
    private readonly Dictionary<Ninja, Mat[]> primary;
    private readonly Mat[] sword, upper, first, second;
    private readonly double upperReadyBrightness;
    private readonly BloodShadowLayout layout;
    private readonly Mat gray = new(), small = new(), scores = new();
    private Ninja ninja;
    private int taps, scanSlot;
    private long nextAction, unchargedSince, nextIdentification;
    private bool rearmed, searchPrepared, upperWentDark;
    private Task<bool>? press;
    private ScreenPoint? branch;
    private (ScreenPoint First, ScreenPoint Second)? pair;
    internal bool LowerPrimary => ninja == Ninja.Pepper;

    public FamilyAbyssNinjutsu(string assets, BloodShadowLayout layout)
    {
        this.layout = layout;
        primary = new()
        {
            [Ninja.Weili] = Load("weili", scales: true),
            [Ninja.Hayabusa] = Load("hayabusa", scales: true),
            [Ninja.Pepper] = Load("pepper", scales: true),
            [Ninja.Blood] = Load("blood", scales: true)
        };
        sword = Load("weili-sword");
        upper = Load("pepper-upper");
        upperReadyBrightness = upper.Length == 0 ? 0 : Cv2.Mean(upper[0]).Val0 * .82;
        first = Load("blood-first");
        second = Load("blood-second");

        Mat[] Load(string name, bool scales = false)
        {
            using var embedded = typeof(FamilyAbyssNinjutsu).Assembly
                .GetManifestResourceStream("Ninja3.Abyss.Ninjutsu." + name + ".png");
            string path = Path.Combine(assets, "abyss", "ninjutsu", name + ".png");
            if (embedded is null && !File.Exists(path)) return [];
            var icon = embedded is null ? Cv2.ImRead(path, ImreadModes.Grayscale) :
                Mat.FromStream(embedded, ImreadModes.Grayscale);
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

    private Ninja Identify(Mat rgba, ScreenPoint point, double best, int tolerance)
    {
        var box = Around(point, 44);
        using var area = new Mat(rgba, box);
        Cv2.CvtColor(area, gray, ColorConversionCodes.RGBA2GRAY);
        Ninja detected = Ninja.Unknown;
        foreach (var (character, icons) in primary)
        {
            double score = Best(gray, icons, out var center);
            if (score <= best || Math.Abs(point.X - box.X - center.X) > tolerance ||
                Math.Abs(point.Y - box.Y - center.Y) > tolerance) continue;
            detected = character;
            best = score;
        }
        return detected;
    }

    // A true result reserves only the ninjutsu button. Weapons, links and cards still run this frame.
    public bool Update(GameScreen screen, Mat rgba, TouchLoop touch, ScreenPoint? ready, Action<string>? status = null)
    {
        long now = screen.Frame.CapturedAt;
        if (press is { IsCompleted: false }) return true;
        if (press is not null)
        {
            if (press.IsCompletedSuccessfully && press.Result) taps++;
            press = null;
        }
        if (taps > 0 && ready is null)
        {
            if (unchargedSince == 0) unchargedSince = now;
            rearmed |= now - unchargedSince >= Qpc.Milliseconds(550);
        }
        else unchargedSince = 0;
        if (now < nextAction || ninja == Ninja.Unknown && ready is null) return ninja != Ninja.Unknown;

        ScreenPoint? target = null;
        if (ready is { } charge && (taps == 0 || rearmed))
        {
            if (ninja == Ninja.Unknown) ninja = Identify(rgba, charge, .85, 8);
            // Hayabusa keeps the same primary artwork and a full white ring while his ultimate runs.
            if (ninja != Ninja.Unknown && AbyssVision.FamilyGaugeHasGold(rgba, charge) &&
                (taps == 0 || Identify(rgba, charge, .85, 8) == ninja))
            {
                taps = 0;
                rearmed = false;
                pair = null;
                branch = null;
                upperWentDark = false;
                target = charge;
            }
        }
        if (ninja == Ninja.Unknown)
        {
            nextAction = now + Qpc.Milliseconds(95);
            return false;
        }
        if (target is null && taps > 0)
        {
            if (ninja == Ninja.Hayabusa || ninja == Ninja.Pepper && taps >= 3) return true;
            searchPrepared = false;
            if (ninja == Ninja.Blood) target = BloodBranch(rgba);
            else
            {
                var icon = ninja == Ninja.Pepper ? upper : sword;
                branch ??= Find(rgba, icon);
                if (branch is { } cached)
                {
                    if (ninja == Ninja.Pepper && !UpperBright(rgba, cached)) upperWentDark |= taps == 2;
                    else if ((ninja != Ninja.Pepper || taps != 2 || upperWentDark) && At(rgba, cached, icon))
                        target = cached;
                }
            }
        }
        if (target is not { } point)
        {
            nextAction = now + Qpc.Milliseconds(95);
            return true;
        }
        var receipt = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (screen.TapAt(point, touch, pressed: receipt))
        {
            press = receipt.Task;
            nextAction = now + Qpc.Milliseconds(165);
            if (taps < 3) status?.Invoke($"家族深渊已提交{ninja switch { Ninja.Weili => "卫鲤", Ninja.Hayabusa => "隼白",
                Ninja.Pepper => "双椒", _ => "血影" }}{(taps == 0 ? "忍术" : "分招")} ({point.X},{point.Y})。");
        }
        return true;
    }

    private bool UpperBright(Mat rgba, ScreenPoint point)
    {
        // Pepper's cooling tiger can still match its artwork at .94. Wait for its illumination to return.
        var icon = upper[0];
        using var artwork = new Mat(rgba, new Rect(point.X - icon.Width / 2, point.Y - icon.Height / 2,
            icon.Width, icon.Height));
        var mean = Cv2.Mean(artwork);
        return .299 * mean.Val0 + .587 * mean.Val1 + .114 * mean.Val2 >= upperReadyBrightness;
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
        taps = scanSlot = 0;
        press = null;
        pair = null;
        branch = null;
        rearmed = upperWentDark = false;
        nextAction = unchargedSince = nextIdentification = 0;
    }

    public void Dispose()
    {
        foreach (var icon in primary.Values.SelectMany(items => items).Concat(sword).Concat(upper).Concat(first).Concat(second))
            icon.Dispose();
        gray.Dispose();
        small.Dispose();
        scores.Dispose();
    }
}
