using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class FamilyWarScreen(string assets) : IDisposable
{
    private readonly Mat back = Load(assets, "list-back"), flag = Load(assets, "list-flag"),
        group = Load(assets, "all-join"), enter = Load(assets, "enter"),
        chest = Load(assets, "battle-chest"), remaining = Load(assets, "remaining"),
        empty = Load(assets, "empty-slot"), gray = new(), matches = new();
    private Mat current = null!;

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
            Find(back, new(22, 18, 97, 83), .84) is not null &&
            Find(flag, new(1146, 618, 104, 68), .84) is not null;
    }

    internal ScreenPoint? GroupEntry()
    {
        // Both lists use identical all-members and enabled entry glyphs. Pair them by row.
        if (Find(group, new(545, 10, 199, 500), .76) is not { } label) return null;
        int top = label.Y + 103;
        var button = Find(enter, new(567, top, 146, Math.Min(675 - top, 76)), .80);
        return button is { } at && Yellow(current, at.X + 82, at.Y) ? at : null;
    }

    internal ScreenPoint? PreparationEntry(int phaseY, bool single)
    {
        if (!AllSlotsVacant(phaseY + 83, single ? [385] : [304, 384, 464])) return null;
        int top = phaseY + 185;
        var button = Find(enter, new(567, top, 146, Math.Min(682 - top, 66)), .81);
        return button is { } at && Yellow(current, at.X + 82, at.Y) ? at : null;
    }

    internal ScreenPoint? BattlefieldChest()
    {
        var badge = Find(chest, new(281, 79, 129, 525), .81);
        if (badge is { } at && WeekendVision.Share(current, new(at.X + 15, at.Y - 34, 28, 30),
            static p => p.Item0 > 190 && p.Item1 < 90 && p.Item2 < 90, step: 2) > .39) return at;
        var timer = Find(remaining, new(269, 76, 161, 527), .78);
        return timer is { } timed && Yellow(current, timed.X + 65, timed.Y + 9) ? timed : null;
    }

    internal bool AllSlotsVacant(int centerY, params int[] centers) => centers.All(x =>
    {
        if (Find(empty, new(x - 19, centerY - 24, 38, 48), .92) is not { } at) return false;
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
        foreach (var mat in new[] { back, flag, group, enter, chest, remaining, empty, gray, matches }) mat.Dispose();
    }
}
