using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyWarScreen(string assets) : IDisposable
{
    private readonly Mat back = Load(assets, "list-back"), flag = Load(assets, "list-flag"),
        group = Load(assets, "all-join"), enter = Load(assets, "enter"),
        chest = Load(assets, "battle-chest"), remaining = Load(assets, "remaining"),
        empty = Load(assets, "empty-slot"), preparation = Load(assets, "preparation"),
        singleFormat = Load(assets, "single-format"), lockTitle = LoadClock(assets, "lock-title"),
        lockWindow = LoadClock(assets, "lock-window"), joinSlot = Load(assets, "join-slot"),
        gray = new(), matches = new(), clockInk = new();
    private Mat current = null!;
    private static readonly Rect LockBand = new(440, 159, 332, 60);
    private static readonly Rect LockSeconds = new(695 - LockBand.X, 168 - LockBand.Y, 77, 38);
    private static readonly Scalar ClockFloor = Scalar.All(175);

    internal static bool Yellow(Mat rgba, int x, int y)
    {
        if (x < 0 || y < 0 || x >= rgba.Width || y >= rgba.Height) return false;
        var p = rgba.At<Vec4b>(y, x);
        return p.Item0 > 210 && p.Item1 > 130 && p.Item2 < 154;
    }

    internal bool ReadList(Mat rgba)
    {
        current = rgba;
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        return WeekendVision.Share(rgba, new(1163, 640, 67, 32), static p => p.Item0 > 170, step: 2) > .28 &&
            HasListChrome();
    }

    internal bool HasListChrome() => Find(back, new(22, 18, 97, 83), .84) is not null &&
        Find(flag, new(1146, 618, 104, 68), .84) is not null;

    internal ScreenPoint? GroupEntry()
    {
        // Both lists use identical all-members and enabled entry glyphs. Pair them by row.
        if (Find(group, new(545, 10, 199, 500), .76) is not { } label) return null;
        int top = label.Y + 103;
        var button = Find(enter, new(567, top, 146, Math.Min(675 - top, 76)), .80);
        return button is { } at && Yellow(current, at.X + 82, at.Y) ? at : null;
    }

    // A label clipped out of GroupEntry's search area can only justify scrolling.
    // Its button is not inferred from the label, even when part of it is visible.
    internal ScreenPoint? ClippedGroupLabel()
    {
        int top = 510 - group.Height + 1;
        return Find(group, new(545, top, 199, 682 - top), .76);
    }

    internal (ScreenPoint Button, int Slots)? VacantPreparation()
    {
        // Overlap by at least the complete label: y=242 used to split it across both bands.
        return InSection(new(438, 0, 134, 230 + preparation.Height)) ?? InSection(new(438, 230, 134, 260));

        (ScreenPoint Button, int Slots)? InSection(Rect area)
        {
            if (Find(preparation, area, .88) is not { } label) return null;
            bool single = Find(singleFormat, new(560, label.Y + 37, 167, 93), .88) is not null;
            return PreparationEntry(label.Y, single) is { } button ? (button, single ? 1 : 3) : null;
        }
    }

    private ScreenPoint? PreparationEntry(int phaseY, bool single)
    {
        if (!AllSlotsVacant(phaseY + 83, single ? [385] : [304, 384, 464])) return null;
        int top = phaseY + 185;
        var button = Find(enter, new(567, top, 146, Math.Min(682 - top, 66)), .81);
        return button is { } at && Yellow(current, at.X + 82, at.Y) ? at : null;
    }

    // The same white countdown overlays different arena backgrounds. Suppress
    // those backgrounds on both sides of the match without relaxing the 5 s gate.
    private static Mat LoadClock(string assets, string name)
    {
        var glyph = Load(assets, name);
        if (!glyph.Empty()) Cv2.Subtract(glyph, ClockFloor, glyph);
        return glyph;
    }

    private bool LastFiveSeconds()
    {
        if (lockTitle.Empty() || lockWindow.Empty()) return false;
        using var band = new Mat(gray, LockBand);
        Cv2.Subtract(band, ClockFloor, clockInk);
        using var title = new Mat(clockInk, new Rect(0, 0, 188, 60));
        Cv2.MatchTemplate(title, lockTitle, matches, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(matches, out _, out double score, out _, out _);
        if (score < .95) return false;
        using var digits = new Mat(clockInk, LockSeconds);
        // A blank template would score 1 against every entry with CCOEFF_NORMED.
        Cv2.MinMaxLoc(digits, out double low, out double high, out _, out _);
        if (high <= low) return false;
        Cv2.MatchTemplate(lockWindow, digits, matches, TemplateMatchModes.CCoeffNormed);
        for (int x = 0, width = matches.Width; x < width; x += LockSeconds.Width)
            if (matches.At<float>(0, x) >= .97f) return true;
        return false;
    }

    internal ScreenPoint? FillVacancy(int slots)
    {
        if (slots is not (1 or 3) || !LastFiveSeconds()) return null;

        if (slots == 1) return EmptyCard(new(25, 275, 550, 290));
        return EmptyCard(new(60, 420, 108, 44)) is { } left &&
            EmptyCard(new(250, 440, 111, 54)) is not null &&
            EmptyCard(new(440, 460, 112, 55)) is not null ? left : null;

        ScreenPoint? EmptyCard(Rect area)
        {
            if (Find(joinSlot, area, .87) is not { } at) return null;
            var background = current.At<Vec4b>(at.Y + 16, at.X);
            return background.Item2 - background.Item0 > 30 &&
                background.Item2 - background.Item1 > 18 ? at : null;
        }
    }

    // Only checked on a confirmed team page. The small top-right spinner has a dark
    // center and bright spokes. It is not the shuriken loader that extends admission.
    internal static bool TeamRequestPending(Mat image) =>
        WeekendVision.Share(image, new(1239, 7, 36, 36), static p => WeekendVision.Minimum(p) > 45) >= .06 &&
        WeekendVision.Share(image, new(1252, 19, 10, 10), static p => WeekendVision.Maximum(p) < 48) >= .9;

    internal static bool IsTeamLoadingScreen(Mat image)
    {
        if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height || image.Type() != MatType.CV_8UC4)
            return false;
        // Dark loading plate plus the game's bottom-right shuriken and text.
        // A black transition or a dimmed battle cannot renew an admission.
        return WeekendVision.Share(image, new(50, 65, 1030, 510),
                static p => WeekendVision.Maximum(p) < 18, step: 15) >= .99 &&
            WeekendVision.Share(image, new(1137, 582, 99, 83),
                static p => WeekendVision.Minimum(p) > 155, step: 2) >= .055 &&
            WeekendVision.Share(image, new(1128, 674, 109, 34),
                static p => WeekendVision.Minimum(p) > 55, step: 2) >= .035;
    }

    internal ScreenPoint? BattlefieldChest()
    {
        var badge = Find(chest, new(281, 79, 129, 525), .81);
        if (badge is { } at && WeekendVision.Share(current, new(at.X + 15, at.Y - 34, 28, 30),
            static p => p.Item0 > 190 && p.Item1 < 90 && p.Item2 < 90, step: 2) > .39) return at;
        var timer = Find(remaining, new(269, 76, 161, 527), .78);
        if (timer is { } timed && Yellow(current, timed.X + 65, timed.Y + 9)) return timed;
        // When the source card scrolls out of view, the same timer follows the
        // list as a floating badge next to Back, above the inline timer ROI.
        // The pinned chief timer starts at y=14 on the next team card.
        var floating = Find(remaining, new(269, 10, 161, 51), .89);
        return floating is { } top && Yellow(current, top.X + 65, top.Y + 9) &&
            Yellow(current, top.X - 187, top.Y + 5)
            ? new(top.X - 126, top.Y) : null;
    }

    internal bool AllSlotsVacant(int centerY, params int[] centers) => centers.All(x =>
    {
        if (Find(empty, new(x - 30, centerY - 24, 60, 48), .92) is not { } at) return false;
        return WeekendVision.Share(current, new(at.X - 9, at.Y - 14, 18, 28),
            static p => WeekendVision.Minimum(p) > 225) > .16;
    });

    private ScreenPoint? Find(Mat glyph, Rect box, double threshold)
    {
        if (glyph.Empty() || box.Width < glyph.Width || box.Height < glyph.Height || box.X < 0 || box.Y < 0 ||
            box.Right > gray.Width || box.Bottom > gray.Height) return null;
        using var crop = new Mat(gray, box);
        Cv2.MatchTemplate(crop, glyph, matches, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(matches, out _, out double score, out _, out Point at);
        return score >= threshold ? new(box.X + at.X + glyph.Width / 2, box.Y + at.Y + glyph.Height / 2) : null;
    }

    private static Mat Load(string assets, string name) =>
        Cv2.ImRead(Path.Combine(assets, "family-war", name + ".png"), ImreadModes.Grayscale);

    public void Dispose()
    {
        foreach (var mat in new[] { back, flag, group, enter, chest, remaining, empty, preparation, singleFormat,
                     lockTitle, lockWindow, joinSlot, gray, matches, clockInk })
            mat.Dispose();
    }
}
