using OpenCvSharp;

namespace Ninja3Worker;

internal enum BountyTerrain { Unconfirmed, Ground, Rope, Boss }

internal readonly record struct BountyBattleScreen(FrameStamp Frame, BountyTerrain Terrain, ScreenPoint? Ninjutsu,
    bool OnRope = false, ScreenPoint? AdditionalWeapon = null, ScreenPoint? FollowUpNinjutsu = null,
    bool LowCoinBand = false)
{
    public bool Active => Terrain != BountyTerrain.Unconfirmed;
}

internal sealed class BountyBattleReader : IDisposable
{
    private readonly HudButton slide, jump, rope;
    private readonly bool readGroundCoins;
    private readonly Mat bossPortrait;
    private readonly Mat bossLevel;
    private readonly Mat bossMask;
    private readonly Mat hayabusaName, hayabusaPortrait, shadowName, shadowPortrait;
    private readonly TemplatePreview hayabusaPreview, shadowPreview;
    private readonly Mat nameSmall = new();
    private readonly BattleNinjutsuReader ninjutsuReader;
    private readonly Mat gray = new();
    private readonly Mat mask = new();
    private readonly Mat hsv = new();
    private readonly Mat scores = new();
    private bool bossSeen;

    public BountyBattleReader(string assets, Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu = null, bool readGroundCoins = false)
    {
        this.readGroundCoins = readGroundCoins;
        slide = GroundButton("battle-slide");
        jump = GroundButton("battle-jump");
        var down = Read("battle-down", bright: true);
        rope = new(down, .88, down.Flip(FlipMode.X));
        bossPortrait = Read("bounty-combat/boss-portrait-frame");
        bossLevel = Read("bounty-combat/boss-level-label");
        hayabusaName = Read("hayabusa-name");
        hayabusaPortrait = Read("hayabusa-portrait");
        shadowName = Read("hayabusa-shadow-name");
        shadowPortrait = Read("hayabusa-shadow-portrait");
        hayabusaPreview = new(hayabusaName, 2);
        shadowPreview = new(shadowName, 2);
        bossMask = new Mat(bossPortrait.Size(), MatType.CV_8UC1, Scalar.Black);
        int height = bossMask.Height, width = bossMask.Width;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int square = (x - 36) * (x - 36) + (y - 35) * (y - 35);
                if (square is >= 784 and <= 1369 && !(x > 40 && y > 40))
                    bossMask.Set(y, x, (byte)255);
            }
        ninjutsuReader = new(assets, alternateNinjutsu);

        HudButton GroundButton(string name)
        {
            // A pressed button contracts during the swipe. Both sizes are valid ground HUD.
            Mat image = Read(name, bright: true);
            return new(image, .92, readGroundCoins ? image.Resize(default, .94, .94) : null);
        }

        Mat Read(string name, bool bright = false)
        {
            Mat image = Cv2.ImRead(Path.Combine(assets, name + ".png"), ImreadModes.Grayscale);
            if (image.Empty())
            {
                image.Dispose();
                throw new FileNotFoundException($"缺少悬赏战斗模板 {name}。");
            }
            if (bright)
                Cv2.InRange(image, new Scalar(200), new Scalar(255), image);
            return image;
        }
    }

    public void Reset() => bossSeen = false;

    public (ScreenPoint? Ready, ScreenPoint? FollowUp) ReadNinjutsu(Mat rgba, bool onRope, bool allowWhiteCharge = false,
        Mat? frameGray = null) => ninjutsuReader.ReadButtons(rgba, onRope, allowWhiteCharge, frameGray);

    public BountyBattleScreen Read(FrameStamp frame, Mat rgba, bool chargeThroughoutBattle = false) =>
        Read(frame, rgba, frameGray: null, chargeThroughoutBattle);

    internal BountyBattleScreen Read(FrameStamp frame, Mat rgba, Mat? frameGray, bool chargeThroughoutBattle = false)
    {
        if (frameGray is null)
        {
            Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
            frameGray = gray;
        }
        bool onRope = rope.Visible(frameGray, new(120, 565, 150, 135), scores);
        bool ground = !onRope && slide.Visible(frameGray, new(80, 550, 230, 165), scores) &&
            jump.Visible(frameGray, new(1010, 550, 180, 165), scores);
        bool controls = ground || onRope;
        bool boss = bossSeen && controls || BossPortrait(rgba, frameGray) || BossBar(rgba);
        (ScreenPoint? Ready, ScreenPoint? FollowUp) ninjutsu = default;
        if (controls)
        {
            // The controls already confirm the battle, so no idle-icon search is needed.
            if (boss || chargeThroughoutBattle)
                ninjutsu = ReadNinjutsu(rgba, onRope, chargeThroughoutBattle, frameGray);
        }
        else
        {
            var icon = bossSeen || boss ? ninjutsuReader.Read(rgba, frameGray, onRope, chargeThroughoutBattle) : default;
            if (!(boss && icon.Visible) && icon.FollowUp is null)
                return new(frame, BountyTerrain.Unconfirmed, null);
            ninjutsu = (icon.Ready, icon.FollowUp);
        }
        bossSeen |= boss;
        return new(frame, bossSeen ? BountyTerrain.Boss : onRope ? BountyTerrain.Rope : BountyTerrain.Ground,
            ninjutsu.Ready, onRope, FollowUpNinjutsu: ninjutsu.FollowUp,
            LowCoinBand: readGroundCoins && !bossSeen && ground && HasLowCoinBand(rgba));
    }

    private static unsafe bool HasLowCoinBand(Mat rgba)
    {
        // Three neighboring columns of spinning coins share the bright upper rim in both low rows.
        int matches = 0, end = rgba.Width - 79;
        for (int y = 395; y <= 510; y += 2)
        {
            var upper = (Vec4b*)rgba.Ptr(y);
            var upperBody = (Vec4b*)rgba.Ptr(y + 9);
            var lower = (Vec4b*)rgba.Ptr(y + 33);
            var lowerBody = (Vec4b*)rgba.Ptr(y + 42);
            for (int x = 390; x < end; x += 2)
            {
                if (Rim(upper[x], upperBody[x]) && Rim(lower[x], lowerBody[x]) &&
                    Rim(upper[x + 40], upperBody[x + 40]) && Rim(lower[x + 40], lowerBody[x + 40]) &&
                    Rim(upper[x + 79], upperBody[x + 79]) && Rim(lower[x + 79], lowerBody[x + 79]) && ++matches >= 2)
                    return true;
            }
        }
        return false;

        static bool Rim(Vec4b top, Vec4b body)
        {
            int light = Math.Min(top.Item0, Math.Min(top.Item1, top.Item2));
            return light > 164 && Math.Max(top.Item0, Math.Max(top.Item1, top.Item2)) - light < 52 &&
                Math.Max(body.Item0, Math.Max(body.Item1, body.Item2)) + 30 < light;
        }
    }

    internal sealed class HudButton : IDisposable
    {
        private const int Block = 3;
        private readonly Mat mask = new(), small = new();
        private readonly double threshold;
        private readonly Variant[] variants;
        private (Variant Variant, Rect Area)? last;

        internal HudButton(Mat image, double threshold, Mat? alternative = null)
        {
            this.threshold = threshold;
            variants = alternative is null ? [Create(image)] : [Create(image), Create(alternative)];

            Variant Create(Mat template)
            {
                Cv2.MeanStdDev(template, out _, out Scalar deviation);
                double energy = deviation.Val0 * deviation.Val0 * template.Total();
                return new(template, new(template, Block), energy * (1 - Math.Pow(threshold + .01, 2)));
            }
        }

        internal bool Visible(Mat gray, Rect bounds, Mat scores)
        {
            using var patch = new Mat(gray, bounds);
            Cv2.InRange(patch, new Scalar(200), new Scalar(255), mask);
            if (last is { } hint && hint.Area.Right <= bounds.Width && hint.Area.Bottom <= bounds.Height)
            {
                // Only presence matters. Recheck every pixel at the last hit. Centering
                // can only reduce the L2 error, which bounds the distance to the line
                // through the centered patch: ||T||² (1 - correlation²). An error
                // smaller than ||T||² also implies a positive dot product.
                using var at = new Mat(mask, hint.Area);
                if (Cv2.Norm(at, hint.Variant.Image, NormTypes.L2SQR) < hint.Variant.ErrorBudget)
                    return true;
            }
            if (Cv2.CountNonZero(mask) == 0 && variants.All(v => v.ErrorBudget > 0)) return false;
            TemplatePreview.Prepare(mask, small, Block);
            foreach (var variant in variants)
            {
                if (!variant.Preview.MayMatch(small, new(0, 0, bounds.Width, bounds.Height), scores, threshold))
                    continue;
                Cv2.MatchTemplate(mask, variant.Image, scores, TemplateMatchModes.CCoeffNormed);
                Cv2.MinMaxLoc(scores, out _, out double value, out _, out Point location);
                if (!double.IsFinite(value) || value < threshold) continue;
                last = (variant, new(location, variant.Image.Size()));
                return true;
            }
            return false;
        }

        private sealed record Variant(Mat Image, TemplatePreview Preview, double ErrorBudget);

        public void Dispose()
        {
            foreach (var variant in variants)
            {
                variant.Image.Dispose();
                variant.Preview.Dispose();
            }
            mask.Dispose();
            small.Dispose();
        }
    }

    private double Match(Mat patch, Mat template, Mat? templateMask = null)
    {
        if (templateMask is null)
            Cv2.MatchTemplate(patch, template, scores, TemplateMatchModes.CCoeffNormed);
        else
            Cv2.MatchTemplate(patch, template, scores, TemplateMatchModes.CCorrNormed, templateMask);
        Cv2.MinMaxLoc(scores, out _, out double value);
        return double.IsFinite(value) ? value : 0;
    }

    private bool BossPortrait(Mat rgba, Mat gray)
    {
        using var label = new Mat(gray, new Rect(444, 32, 46, 38));
        Cv2.InRange(label, new Scalar(206), new Scalar(255), mask);
        using var portrait = new Mat(gray, new Rect(365, 15, 95, 90));
        if (Cv2.CountNonZero(mask) >= 20 && Match(label, bossLevel) >= .94)
        {
            if (Match(portrait, bossPortrait, bossMask) >= .96) return true;
            // Bounty bosses have different portraits. Their Lv label and the two black edges of
            // the filled health bar remain visible even when the scenery shares the bar's hue.
            if (Fraction(rgba, new(495, 69, 70, 8), static p => WeekendVision.Maximum(p) - WeekendVision.Minimum(p) > 80) >= .9 &&
                Fraction(rgba, new(495, 62, 70, 4), static p => WeekendVision.Maximum(p) < 75) >= .9 &&
                Fraction(rgba, new(495, 82, 70, 3), static p => WeekendVision.Maximum(p) < 75) >= .9) return true;
        }
        using var name = new Mat(gray, new Rect(442, 32, 108, 42));
        TemplatePreview.Prepare(name, nameSmall, 2);
        var area = new Rect(0, 0, name.Width, name.Height);
        return shadowPreview.MayMatch(nameSmall, area, scores, .9) &&
                Match(name, shadowName) >= .9 && Match(portrait, shadowPortrait) >= .9 ||
            hayabusaPreview.MayMatch(nameSmall, area, scores, .9) &&
                Match(name, hayabusaName) >= .9 && Match(portrait, hayabusaPortrait) >= .9;
    }

    private bool BossBar(Mat rgba)
    {
        if (Fraction(rgba, new(440, 35, 350, 30), static p => p.Item0 > 205 && p.Item1 > 205 && p.Item2 > 205) < 40d / 10500)
            return false;
        using var bar = new Mat(rgba, new Rect(400, 55, 440, 40));
        Cv2.CvtColor(bar, hsv, ColorConversionCodes.RGB2HSV);
        Cv2.InRange(hsv, new Scalar(0, 110, 75), new Scalar(179, 255, 255), mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        foreach (Point[] contour in contours)
        {
            Rect bounds = Cv2.BoundingRect(contour);
            if (bounds.Width < 24 || bounds.Height is < 6 or > 20 ||
                Cv2.ContourArea(contour) / (bounds.Width * bounds.Height) < .65)
                continue;
            int x = bounds.X + 400, y = bounds.Y + 55;
            if (Dark(new(x, y - 4, bounds.Width, 4)) && Dark(new(x, y + bounds.Height, bounds.Width, 4)))
                return true;
        }
        return false;

        bool Dark(Rect bounds) => Fraction(rgba, bounds, static p => p.Item0 < 55 && p.Item1 < 55 && p.Item2 < 55) >= .85;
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

    public void Dispose()
    {
        slide.Dispose();
        jump.Dispose();
        rope.Dispose();
        hayabusaPreview.Dispose();
        shadowPreview.Dispose();
        nameSmall.Dispose();
        foreach (Mat image in new[] { bossPortrait, bossLevel, bossMask,
            hayabusaName, hayabusaPortrait, shadowName, shadowPortrait, gray, mask, hsv, scores })
            image.Dispose();
        ninjutsuReader.Dispose();
    }
}

// Shared team combat. Oni advances on its own; bounty and boss routes skate to collect coins.
internal sealed class BountyBattle(bool autoRuns = false, string? assets = null, bool requireBossBar = true) : IDisposable
{
    private readonly BattleKernel kernel = new(assets, autoRuns ? NinjutsuMode.Oni : NinjutsuMode.Bounty,
        requireBossBar: requireBossBar);
    private BattleFrameOrder decisions;
    private long generation;
    private long nextHudScan;
    private long lastHudAction;
    private readonly long[] lastSlot = new long[TeamBattleHud.Slots];

    public void Update(BountyBattleScreen screen, TouchLoop touch, bool rewardQuotaExhausted = false, Mat? hud = null,
        Mat? skillHud = null)
    {
        FrameStamp frame = screen.Frame;
        if (!decisions.Advance(frame, touch, stopping: !screen.Active)) return;
        if (generation != frame.Generation)
        {
            generation = frame.Generation;
            Reset(frame, touch);
            if (!autoRuns && screen.Terrain != BountyTerrain.Boss) return;
        }
        if (!screen.Active)
        {
            Reset(frame, touch);
            return;
        }
        kernel.DriveGround(frame, touch,
            !autoRuns && screen.Terrain == BountyTerrain.Ground && !screen.OnRope, screen.LowCoinBand);

        bool useSkills = autoRuns || screen.Terrain == BountyTerrain.Boss;
        if (!useSkills)
        {
            ResetSkills(frame, touch);
            if (hud is null) return;
        }
        long now = Qpc.Now;
        var current = new GameScreen(frame, GameScene.Battle);
        if (hud is not null && now >= nextHudScan)
        {
            nextHudScan = now + Qpc.Milliseconds(110);
            // Open only slots with a ready border or a picked-up card. Use a separate finger so
            // these taps don't replace the weapon sequence or a ninjutsu cast.
            for (int slot = 0; slot < (autoRuns ? 6 : 2); slot++)
            {
                if (now - lastSlot[slot] < Qpc.Milliseconds(650) ||
                    TeamBattleHud.Ready(hud, autoRuns, slot) is not { } point ||
                    !current.TapAt(point, touch, finger: 5)) continue;
                lastHudAction = lastSlot[slot] = now;
                break;
            }
        }
        if (!useSkills) return;

        var pixels = skillHud ?? hud;
        if (pixels is not null) kernel.Ninjutsu.ObserveCharacter(pixels, frame.CapturedAt);
        var ready = screen.FollowUpNinjutsu is null && pixels is not null
            ? kernel.Ninjutsu.ReadPrimary(pixels, screen.Ninjutsu, includePortrait: autoRuns, requireGold: !autoRuns)
            : screen.Ninjutsu;
        kernel.UpdateNinjutsu(current, touch, ready, screen.FollowUpNinjutsu, pixels, rewardQuotaExhausted);
        // Inner slots are handled as activity actions above; only the outer two are weapons.
        kernel.TryWeapon(current, touch, pixels, innerY: null, sceneSkill: autoRuns ? null : screen.AdditionalWeapon);
    }

    public void Reset(FrameStamp frame, TouchLoop touch)
    {
        kernel.Stop(frame, touch);
        nextHudScan = 0;
        if (lastHudAction == 0) return;
        touch.Revoke(frame, 5);
        lastHudAction = 0;
        Array.Clear(lastSlot);
    }

    private void ResetSkills(FrameStamp frame, TouchLoop touch)
    {
        kernel.Ninjutsu.Stop(frame, touch);
        kernel.ResetWeapons(frame, touch);
    }

    public void Dispose() => kernel.Dispose();
}
