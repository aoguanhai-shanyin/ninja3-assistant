using OpenCvSharp;

namespace Ninja3Worker;

internal enum AbyssPhase { Unknown, Preparation, Rewards, Relay, Result, Battle }
internal enum AbyssReward { Unknown, Available, Claimed, Pending }

internal readonly record struct AbyssScreen(FrameStamp Frame, AbyssPhase Phase, int? Dungeon = null,
    ScreenPoint? FreeRelay = null, ScreenPoint? Ninjutsu = null, ScreenPoint? VisibleNinjutsu = null,
    ScreenPoint[]? Weapons = null, bool Jump = false)
{
    public static readonly ScreenPoint[] DungeonTabs = [new(290, 605), new(655, 605), new(1027, 605)];
    public static readonly int[] RewardRows = [305, 436];
    public ScreenPoint? BackToAdventure => Phase == AbyssPhase.Preparation ? new(42, 43) : null;
    public ScreenPoint? OpenRewardPanel => Phase == AbyssPhase.Preparation ? new(494, 441) : null;
    public ScreenPoint? StartChallenge => Phase == AbyssPhase.Preparation ? new(1067, 444) : null;
    public ScreenPoint? CloseRewardPanel => Phase == AbyssPhase.Rewards ? new(984, 201) : null;
    public ScreenPoint? CollectReward(int row) =>
        Phase == AbyssPhase.Rewards && (uint)row < RewardRows.Length ? new(920, RewardRows[row]) : null;

    public bool Tap(ScreenPoint point, TouchLoop touch, int finger = 3, int holdMs = 70) =>
        new GameScreen(Frame, GameScene.Unknown).TapAt(point, touch, finger, holdMs);
}

internal sealed class AbyssVision(BountyBattleReader combat) : IDisposable
{
    private static readonly (int X, int Y, int Radius)[] Ninjutsu = [(55, 62, 44), (74, 374, 57)];
    private static readonly (int X, int Y, int Radius)[] Weapons =
        [(380, 628, 55), (522, 618, 47), (635, 618, 49), (900, 628, 55)];
    private static readonly (double X, double Y)[] Angles = Enumerable.Range(0, 48)
        .Select(i => (Math.Cos(i * Math.Tau / 48), Math.Sin(i * Math.Tau / 48))).ToArray();
    private readonly Mat white = new();

    public static bool AdventureLayout(Mat rgba) =>
        Ratio(rgba, new(395, 8, 170, 58), Dark) >= .95 &&
        Ratio(rgba, new(298, 553, 30, 28), Gold) >= .9 &&
        Ratio(rgba, new(956, 553, 30, 28), Gold) >= .9;

    public AbyssScreen Read(FrameStamp frame, Mat rgba, bool inRound, bool allowRelay = true)
    {
        if (ReadMenu(frame, rgba) is { } menu) return menu;
        if (Ratio(rgba, new(506, 48, 267, 47), static p => p.Item1 > 210 &&
            p.Item1 - p.Item0 > 22 && p.Item1 - p.Item2 > 100) > .15)
        {
            if (allowRelay)
                foreach (int x in new[] { 445, 646, 850 })
                    if (IsFreeRelay(rgba, x, white))
                        return new(frame, AbyssPhase.Relay, FreeRelay: new(x, 350));
            return new(frame, AbyssPhase.Relay);
        }
        if (Ratio(rgba, new(80, 534, 1120, 3), static p => Minimum(p) > 185) > .2 &&
            Ratio(rgba, new(270, 253, 730, 274), Dark) > .65)
            return new(frame, AbyssPhase.Result);
        if (!inRound && Ratio(rgba, new(503, 19, 278, 65), Dark) <= .65)
            return new(frame, AbyssPhase.Unknown);
        var state = combat.Read(frame, rgba);
        if (!state.Active)
            return new(frame, AbyssPhase.Unknown);

        ScreenPoint? ninjutsu = ChargedNinjutsu(rgba), visibleNinjutsu = null;
        foreach (var (x, y, radius) in Ninjutsu)
        {
            if (Ring(rgba, x, y, radius, static p => Gold(p) || Minimum(p) >= 223) >= .70 &&
                Ring(rgba, x, y, radius - 9, Dark) >= .60)
                visibleNinjutsu = new(x, y);
        }
        var weapons = Weapons.Where(weapon => Ring(rgba, weapon.X, weapon.Y, weapon.Radius, static p => Minimum(p) >= 221) >= .88 &&
            Ring(rgba, weapon.X, weapon.Y, weapon.Radius, static p => p.Item0 >= 160 &&
                p.Item0 - p.Item1 >= 65 && p.Item0 - p.Item2 >= 65) <= .60 &&
            Ring(rgba, weapon.X, weapon.Y, weapon.Radius - 12, static p => Maximum(p) < 110) >= .55)
            .Select(weapon => new ScreenPoint(weapon.X, weapon.Y)).ToArray();
        bool hazard = state.Terrain == BountyTerrain.Ground && Ratio(rgba, new(407, 350, 130, 140),
            static p => p.Item0 > 195 && p.Item0 - p.Item1 > 95 && p.Item0 - p.Item2 > 100) >= 20d / (130 * 140);
        return new(frame, AbyssPhase.Battle, Ninjutsu: ninjutsu, VisibleNinjutsu: visibleNinjutsu, Weapons: weapons, Jump: hazard);

    }

    public static AbyssScreen? ReadMenu(FrameStamp frame, Mat rgba)
    {
        if (Dungeon(rgba) is not { } dungeon) return null;
        if (Ratio(rgba, new(130, 487, 1052, 4), Gold) > .45 &&
            Ratio(rgba, new(165, 420, 265, 40), Dark) > .65)
            return new(frame, AbyssPhase.Preparation, dungeon);
        if (ColorMatches(new(511, 207, 59, 5), new(88, 73, 104)) &&
            ColorMatches(new(511, 363, 59, 5), new(165, 149, 199)) &&
            ColorMatches(new(511, 493, 59, 5), new(165, 149, 199)) &&
            Ratio(rgba, new(957, 180, 52, 39), static p => Minimum(p) > 220) >= .23)
            return new(frame, AbyssPhase.Rewards, dungeon);
        return null;

        bool ColorMatches(Rect bounds, Scalar target)
        {
            using var area = new Mat(rgba, bounds);
            var color = Cv2.Mean(area);
            return Math.Abs(color.Val0 - target.Val0) < 10 && Math.Abs(color.Val1 - target.Val1) < 10 &&
                Math.Abs(color.Val2 - target.Val2) < 10;
        }
    }

    public static AbyssReward RewardAt(Mat rgba, int y)
    {
        Rect status = new(873, y - 12, 98, 24);
        if (Ratio(rgba, status, Gold) > .25)
            return AbyssReward.Available;
        if (Ratio(rgba, status, static p => p.Item2 - p.Item0 > 20 && p.Item0 - p.Item1 > 8) > .4 &&
            Ratio(rgba, status, static p => p.Item0 < 180 && p.Item0 - p.Item1 > 40 && p.Item1 - p.Item2 > 25) > .12 &&
            Ratio(rgba, new(838, y - 7, 9, 14), Gold) > .85)
            return AbyssReward.Claimed;
        return Ratio(rgba, status, static p => Maximum(p) - Minimum(p) < 16 && Minimum(p) > 120) > .6
            ? AbyssReward.Pending : AbyssReward.Unknown;
    }

    public static bool FamilyShortcutVisible(Mat rgba) =>
        Ratio(rgba, new(1036, 320, 78, 88), Dark) > .5 &&
        Ratio(rgba, new(1040, 325, 70, 42), Gold) > .09 &&
        Ratio(rgba, new(1040, 369, 70, 32), static p => Minimum(p) > 215) > .10;

    private static int? Dungeon(Mat rgba)
    {
        int? selected = null;
        for (int i = 0; i < AbyssScreen.DungeonTabs.Length; i++)
        {
            if (Ratio(rgba, new(AbyssScreen.DungeonTabs[i].X - 110, 700, 35, 16),
                static p => p.Item0 > 85 && p.Item0 - p.Item1 > 18 && p.Item1 - p.Item2 > 35) <= .8)
                continue;
            if (selected is not null)
                return null;
            selected = i;
        }
        return selected;
    }

    public static ScreenPoint? ChargedNinjutsu(Mat rgba)
    {
        foreach (var (x, y, radius) in Ninjutsu)
            if (HasRing(rgba, x, y, radius, Gold, .88))
                return new(x, y);
        return null;
    }

    private static readonly (int X, int Y, int Radius)[] FamilyGauges =
        [(64, 68, 50), (64, 220, 50), (64, 362, 50), (75, 334, 57), (82, 338, 64), (75, 374, 58)];
    private const int RingThickness = 9;
    private static readonly Dictionary<int, Point[]> RingOffsets = Ninjutsu.SelectMany(g => new[] { g.Radius, g.Radius - 9 })
        .Concat(Weapons.SelectMany(g => new[] { g.Radius, g.Radius - 12 }))
        .Concat(FamilyGauges.SelectMany(g => new[] { g.Radius, g.Radius - 8, g.Radius + 8 })).Distinct()
        .ToDictionary(radius => radius, radius => Angles.SelectMany(angle => Enumerable.Range(-4, RingThickness)
            .Select(offset => new Point((int)Math.Round((radius + offset) * angle.X),
                (int)Math.Round((radius + offset) * angle.Y)))).ToArray());

    public static ScreenPoint? FullFamilyGauge(Mat rgba, bool knownLowerSkill = false, bool includePortrait = true)
    {
        foreach (var (x, y, r) in FamilyGauges)
        {
            if (y == 220 && !includePortrait) continue;
            // The large blue follow-up button at y374 keeps a white ring after all its charges are spent.
            if (y == 374 && !knownLowerSkill) continue;
            if (IsFullFamilyGauge(rgba, x, y, r)) return new(x, y);
        }
        return null;
    }

    internal static bool IsFullFamilyGauge(Mat rgba, int x, int y, int r)
    {
        // The gauge fills counterclockwise towards the top separator. The first segment to its right fills last.
        bool filled = false;
        for (int radius = r - 3; radius <= r + 3 && !filled; radius++)
            filled = Lit(rgba.At<Vec4b>(y - (int)Math.Round(radius * Math.Cos(Math.PI / 30)),
                x + (int)Math.Round(radius * Math.Sin(Math.PI / 30))));
        if (!filled) return false;
        // The blue primary turns solid white during its cutscene. Its ready ring has a gold arc.
        if (y == 334 && !HasRing(rgba, x, y, r, Gold, .1)) return false;
        return HasRing(rgba, x, y, r, Lit, .96) && HasRing(rgba, x, y, r - 8, Dark, .90) &&
            HasRing(rgba, x, y, r + 8, Dark, .90);

        static bool Lit(Vec4b p) => Gold(p) || Minimum(p) > 190 && Maximum(p) - Minimum(p) < 52;
    }

    internal static bool FamilyGaugeHasGold(Mat rgba, ScreenPoint center)
    {
        int r = Array.Find(FamilyGauges, g => g.X == center.X && g.Y == center.Y).Radius;
        return r > 0 && HasRing(rgba, center.X, center.Y, r, Gold, .1);
    }

    internal static unsafe bool IsFreeRelay(Mat rgba, int x, Mat white)
    {
        using var patch = new Mat(rgba, new Rect(x - 8, 439, 47, 34));
        Cv2.InRange(patch, new Scalar(213, 213, 213, 0), new Scalar(255, 255, 255, 255), white);
        Cv2.FindContours(white, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        Rect[] glyphs = contours.Where(contour => Cv2.ContourArea(contour) > 10).Select(Cv2.BoundingRect).ToArray();
        if (glyphs.Length != 1 || glyphs[0] is not { Width: >= 11 and <= 22, Height: >= 18 and <= 26 } digit)
            return false;
        int edges = 0, hole = 0;
        int count = 0;
        for (int y = digit.Height / 3; y < digit.Height * 2 / 3; y++)
        {
            byte* row = (byte*)white.Ptr(digit.Y + y) + digit.X;
            bool left = false, right = false;
            for (int col = 0; col < digit.Width / 4; col++)
            {
                left |= row[col] != 0;
                right |= row[digit.Width - col - 1] != 0;
            }
            if (left && right) edges++;
            for (int col = digit.Width / 3; col < digit.Width * 2 / 3; col++)
            {
                if (row[col] == 0) hole++;
                count++;
            }
        }
        return edges > (digit.Height * 2 / 3 - digit.Height / 3) * .8 && hole > count * .8;
    }

    private static bool HasRing(Mat frame, int x, int y, int radius, Func<Vec4b, bool> predicate, double threshold) =>
        Ring(frame, x, y, radius, predicate, (int)Math.Ceiling(threshold * Angles.Length)) >= threshold;

    private static unsafe double Ring(Mat frame, int x, int y, int radius, Func<Vec4b, bool> predicate,
        int minimumHits = 0)
    {
        byte* pixels = (byte*)frame.Data;
        long stride = frame.Step();
        int hits = 0;
        var offsets = RingOffsets[radius];
        for (int sample = 0; sample < offsets.Length; sample += RingThickness)
        {
            for (int i = sample; i < sample + RingThickness; i++)
            {
                int row = y + offsets[i].Y;
                int column = x + offsets[i].X;
                if ((uint)row < FrameLoop.Height && (uint)column < FrameLoop.Width &&
                    predicate(((Vec4b*)(pixels + row * stride))[column]))
                {
                    hits++;
                    break;
                }
            }
            if (minimumHits != 0)
            {
                if (hits >= minimumHits) break;
                if (hits + Angles.Length - 1 - sample / RingThickness < minimumHits) return 0;
            }
        }
        return (double)hits / Angles.Length;
    }

    private static unsafe double Ratio(Mat frame, Rect area, Func<Vec4b, bool> matches)
    {
        int count = 0;
        for (int y = area.Y; y < area.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)frame.Ptr(y);
            for (int x = area.X; x < area.Right; x++)
                if (matches(row[x])) count++;
        }
        return count / (double)(area.Width * area.Height);
    }

    private static bool Gold(Vec4b p) => p.Item0 >= 216 && p.Item1 >= 135 && p.Item0 - p.Item1 >= 14 && p.Item0 - p.Item2 >= 75;
    private static bool Dark(Vec4b p) => Maximum(p) < 65;
    private static int Minimum(Vec4b p) => Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
    private static int Maximum(Vec4b p) => Math.Max(p.Item0, Math.Max(p.Item1, p.Item2));
    public void Dispose() { white.Dispose(); combat.Dispose(); }
}
