using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class HayabusaRelayNinjutsu : IDisposable
{
    private static readonly Rect DragonArea = new(33, 304, 98, 72);
    private static readonly Point[] Runes = [new(82, -51), new(91, -19), new(89, 18), new(71, 55)];
    private readonly Mat dragon, gray = new(), scores = new();

    public HayabusaRelayNinjutsu(string assets)
    {
        dragon = Cv2.ImRead(Path.Combine(assets, "hayabusa-relay-dragon.png"), ImreadModes.Grayscale);
        if (dragon.Size() == new Size(80, 54)) return;
        Dispose();
        throw new InvalidDataException("缺少隼白训练接力忍术的蓝龙按钮模板。");
    }

    public ScreenPoint? FollowUp(Mat rgba) => FollowUp(rgba, out _);

    public ScreenPoint? FollowUp(Mat rgba, out bool visible)
    {
        using var area = new Mat(rgba, DragonArea);
        Cv2.CvtColor(area, gray, ColorConversionCodes.RGBA2GRAY);
        Cv2.MatchTemplate(gray, dragon, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double score, out _, out Point at);
        visible = score >= .78;
        if (!visible) return null;
        var center = new ScreenPoint(DragonArea.X + at.X + 40, DragonArea.Y + at.Y + 27);
        foreach (Point rune in Runes)
            if (Lit(rgba, center.X + rune.X, center.Y + rune.Y)) return center;
        return null;
    }

    // The timer ring drains continuously. The smaller blue glyphs are the follow-up prompt.
    // The surrounding black outline distinguishes each rune from a blue combat effect.
    private static unsafe bool Lit(Mat rgba, int x, int y)
    {
        int lit = 0, dark = 0;
        for (int dy = -11; dy <= 11; dy++)
        {
            byte* p = (byte*)rgba.Ptr(y + dy) + (x - 11) * 4;
            for (int dx = -11; dx <= 11; dx++, p += 4)
            {
                if (Math.Abs(dx) <= 5 && Math.Abs(dy) <= 5)
                {
                    if (p[2] > 180 && p[1] > 135 && p[2] > p[0] + 30 && p[1] > p[0] + 9) lit++;
                }
                else if (Math.Max(p[0], Math.Max(p[1], p[2])) <= 70) dark++;
            }
        }
        return lit >= 37 && dark >= 15;
    }

    public void Dispose()
    {
        dragon.Dispose();
        gray.Dispose();
        scores.Dispose();
    }
}
