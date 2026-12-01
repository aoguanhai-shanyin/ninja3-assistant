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
    private readonly Mat slide;
    private readonly Mat jump;
    private readonly Mat pressedSlide = new(), pressedJump = new();
    private readonly bool readGroundCoins;
    private readonly Mat ropeDown;
    private readonly Mat ropeUp = new();
    private readonly Mat bossPortrait;
    private readonly Mat bossLevel;
    private readonly Mat bossMask;
    private readonly Mat hayabusaName, hayabusaPortrait, shadowName, shadowPortrait;
    private readonly Mat skill;
    private readonly Mat upperSkill = new();
    private readonly Mat compactUpperSkill = new();
    private readonly Mat chainSkill = new();
    private readonly Mat redSkill;
    private readonly Mat gray = new();
    private readonly Mat mask = new();
    private readonly Mat hsv = new();
    private readonly Mat scores = new();
    private readonly Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu;
    private bool bossSeen;

    public BountyBattleReader(string assets, Func<Mat, Mat, ScreenPoint?>? alternateNinjutsu = null, bool readGroundCoins = false)
    {
        this.alternateNinjutsu = alternateNinjutsu;
        this.readGroundCoins = readGroundCoins;
        slide = Read("battle-slide", bright: true);
        jump = Read("battle-jump", bright: true);
        if (readGroundCoins)
        {
            // A pressed button contracts during the swipe. Its up/down silhouettes are both valid ground HUD.
            Cv2.Resize(slide, pressedSlide, default, .94, .94);
            Cv2.Resize(jump, pressedJump, default, .94, .94);
        }
        ropeDown = Read("battle-down", bright: true);
        Cv2.Flip(ropeDown, ropeUp, FlipMode.X);
        bossPortrait = Read("bounty-combat/boss-portrait-frame");
        bossLevel = Read("bounty-combat/boss-level-label");
        hayabusaName = Read("hayabusa-name");
        hayabusaPortrait = Read("hayabusa-portrait");
        shadowName = Read("hayabusa-shadow-name");
        shadowPortrait = Read("hayabusa-shadow-portrait");
        bossMask = new Mat(bossPortrait.Size(), MatType.CV_8UC1, Scalar.Black);
        int height = bossMask.Height, width = bossMask.Width;
        for (int y = 0; y < height; y++)
            for (int x = 0; x < width; x++)
            {
                int square = (x - 36) * (x - 36) + (y - 35) * (y - 35);
                if (square is >= 784 and <= 1369 && !(x > 40 && y > 40))
                    bossMask.Set(y, x, (byte)255);
            }
        skill = Read("ninjutsu-icon");
        Cv2.Resize(skill, upperSkill, default, .89, .89, InterpolationFlags.Area);
        Cv2.Resize(skill, compactUpperSkill, default, .78, .78, InterpolationFlags.Area);
        Cv2.Resize(skill, chainSkill, default, 1.11, 1.11, InterpolationFlags.Linear);
        redSkill = Read("xumi/red-ninjutsu");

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

    public (ScreenPoint? Ready, ScreenPoint? FollowUp) ReadNinjutsu(Mat rgba, bool onRope, bool allowWhiteCharge = false)
    {
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        var skill = Ninjutsu(rgba, gray, onRope, allowWhiteCharge);
        return (skill.Ready, skill.FollowUp);
    }

    public BountyBattleScreen Read(FrameStamp frame, Mat rgba, bool chargeThroughoutBattle = false) =>
        Read(frame, rgba, frameGray: null, chargeThroughoutBattle);

    internal BountyBattleScreen Read(FrameStamp frame, Mat rgba, Mat? frameGray, bool chargeThroughoutBattle = false)
    {
        if (frameGray is null)
        {
            Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
            frameGray = gray;
        }
        using var rope = new Mat(frameGray, new Rect(120, 565, 150, 135));
        Cv2.InRange(rope, new Scalar(200), new Scalar(255), mask);
        bool onRope = Match(mask, ropeDown) >= .88 || Match(mask, ropeUp) >= .88;
        bool ground = !onRope && GroundButton(frameGray, new(80, 550, 230, 165), slide, pressedSlide) &&
            GroundButton(frameGray, new(1010, 550, 180, 165), jump, pressedJump);
        bool boss = bossSeen && (ground || onRope) || BossPortrait(rgba, frameGray) || BossBar(rgba);
        var ninjutsu = bossSeen || boss || chargeThroughoutBattle && (ground || onRope)
            ? Ninjutsu(rgba, frameGray, onRope, allowWhiteCharge: chargeThroughoutBattle) : default;
        if (!ground && !onRope && !(boss && ninjutsu.Visible) && ninjutsu.FollowUp is null)
            return new(frame, BountyTerrain.Unconfirmed, null);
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

    private bool GroundButton(Mat gray, Rect bounds, Mat template, Mat pressed)
    {
        using var patch = new Mat(gray, bounds);
        Cv2.InRange(patch, new Scalar(200), new Scalar(255), mask);
        return Match(mask, template) >= .92 || readGroundCoins && Match(mask, pressed) >= .92;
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
        return Match(name, shadowName) >= .9 && Match(portrait, shadowPortrait) >= .9 ||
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

    private (bool Visible, ScreenPoint? Ready, ScreenPoint? FollowUp) Ninjutsu(Mat rgba, Mat gray, bool onRope, bool allowWhiteCharge = false)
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

    private static readonly Point[] FeatherCenters = [new(84, -45), new(93, -18), new(87, 16), new(69, 47)];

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
        foreach (Mat image in new[] { slide, jump, pressedSlide, pressedJump, ropeDown, ropeUp, bossPortrait, bossLevel, bossMask,
            hayabusaName, hayabusaPortrait, shadowName, shadowPortrait, skill, upperSkill, compactUpperSkill, chainSkill, redSkill, gray, mask, hsv, scores })
            image.Dispose();
    }
}

// Shared team combat. Oni advances on its own; bounty and boss routes skate to collect coins.
internal sealed class BountyBattle(bool autoRuns = false)
{
    private readonly BattleMovement movement = new();
    private long lowCoinsUntil;
    private long generation;
    private TaskCompletionSource<bool>? cast;
    private long? skillReadySince;
    private long lastReadyFrame;
    private int missingSkillFrames;
    private long lastWeapon;
    private long lastFollowUp;
    private long lastCast;
    private long nextHudScan;
    private long lastHudAction;
    private readonly long[] lastSlot = new long[TeamBattleHud.Slots];

    public void Update(BountyBattleScreen screen, TouchLoop touch, bool rewardQuotaExhausted = false, Mat? hud = null)
    {
        FrameStamp frame = screen.Frame;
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
        if (!autoRuns && screen.Terrain == BountyTerrain.Ground)
        {
            if (screen.LowCoinBand)
                lowCoinsUntil = frame.CapturedAt + Qpc.Milliseconds(300);
            movement.GroundSkate(frame, touch, stayLow: frame.CapturedAt < lowCoinsUntil);
        }
        else
        {
            lowCoinsUntil = 0;
            movement.Stop(frame, touch);
        }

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
            for (int slot = 0; slot < (autoRuns ? TeamBattleHud.Slots : 2); slot++)
            {
                if (now - lastSlot[slot] < Qpc.Milliseconds(650) ||
                    TeamBattleHud.Ready(hud, autoRuns, slot) is not { } point ||
                    !current.TapAt(point, touch, finger: 5)) continue;
                lastHudAction = lastSlot[slot] = now;
                break;
            }
        }
        if (!useSkills) return;

        if (screen.FollowUpNinjutsu is { } nextStage)
        {
            skillReadySince = null;
            if (now - lastFollowUp >= Qpc.Milliseconds(autoRuns ? 230 : 100) &&
                (!autoRuns || now - lastCast >= Qpc.Milliseconds(230)) && current.TapAt(nextStage, touch))
                lastCast = lastFollowUp = now;
        }
        else if (screen.Ninjutsu is { } skill)
        {
            lastReadyFrame = frame.CapturedAt;
            if (rewardQuotaExhausted)
                skillReadySince ??= frame.CapturedAt;
            else
                skillReadySince = null;
            missingSkillFrames = 0;
            if ((!skillReadySince.HasValue || frame.CapturedAt - skillReadySince.Value >= Qpc.Milliseconds(10_000)) &&
                (cast is null || cast.Task.IsCompletedSuccessfully && (!cast.Task.Result || autoRuns)) &&
                (!autoRuns || now - lastCast >= Qpc.Milliseconds(230)))
            {
                var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                if (current.TapAt(skill, touch, pressed: pressed))
                {
                    cast = pressed;
                    lastCast = now;
                }
            }
        }
        else
        {
            if (frame.CapturedAt - lastReadyFrame >= Qpc.Milliseconds(500))
                skillReadySince = null;
            if (cast is not null)
            {
                touch.Revoke(frame, 3);
                if (++missingSkillFrames >= 2) cast = null;
            }
        }
        if (!autoRuns && now - lastWeapon >= Qpc.Milliseconds(400))
        {
            long expires = frame.CapturedAt + Qpc.Milliseconds(200);
            long delay = now + Qpc.Milliseconds(65);
            long last = delay + Qpc.Milliseconds(65);
            if (delay + Qpc.Milliseconds(35) > expires)
                return;
            System.Collections.Immutable.ImmutableArray<TouchStep> weapons =
                screen.AdditionalWeapon is { } extra && last + Qpc.Milliseconds(35) <= expires
                ? [Weapon(new(380, 630), now, true), Weapon(new(900, 630), delay, false), Weapon(extra, last, false)]
                : [Weapon(new(380, 630), now, true), Weapon(new(900, 630), delay, false)];
            if (touch.Submit(new(frame, now, expires, 4, false, weapons)))
                lastWeapon = now;
        }

        static TouchStep Weapon(ScreenPoint point, long when, bool immediate) =>
            new(point.X, point.Y, when, when + Qpc.Milliseconds(15), when + Qpc.Milliseconds(35), immediate, 20);
    }

    public void Reset(FrameStamp frame, TouchLoop touch)
    {
        movement.Stop(frame, touch);
        lowCoinsUntil = 0;
        ResetSkills(frame, touch);
        nextHudScan = 0;
        if (lastHudAction == 0) return;
        touch.Revoke(frame, 5);
        lastHudAction = 0;
        Array.Clear(lastSlot);
    }

    private void ResetSkills(FrameStamp frame, TouchLoop touch)
    {
        if (cast is not null || lastFollowUp != 0) touch.Revoke(frame, 3);
        if (lastWeapon != 0) touch.Revoke(frame, 4);
        cast = null;
        skillReadySince = null;
        missingSkillFrames = 0;
        lastWeapon = lastFollowUp = lastCast = 0;
    }
}
