using OpenCvSharp;

namespace Ninja3Worker;

internal enum XumiPhase { Unknown, Hall, Guide, Lobby, Tasks, Setup, ManualTeam, ScoreReset, Relay, NextTrial, Settled }
internal enum XumiTrial { Fangcun, Daqian }
internal enum XumiLead { Unknown, Empty, Filled }
internal enum XumiEditor { Team, FixedRoster, OwnRoster, Equipment, EquipmentDetail, EquipmentTarget, EquipmentSave }

internal readonly record struct XumiScreen(FrameStamp Frame, XumiPhase Phase, ScreenPoint? Action = null,
    ScreenPoint? Back = null, ScreenPoint? Fangcun = null, ScreenPoint? Daqian = null, XumiTrial? Trial = null,
    XumiLead First = XumiLead.Unknown, XumiLead Second = XumiLead.Unknown, int? Difficulty = null, bool MissingWeapon = false,
    XumiEditor? Editor = null)
{
    public ScreenPoint? EnterTrial(XumiTrial trial) => Phase == XumiPhase.Lobby ?
        trial == XumiTrial.Fangcun ? Fangcun : Daqian : null;
    public ScreenPoint? OpenDailyTasks => Phase == XumiPhase.Lobby ? Action : null;
    public ScreenPoint? ContinueToSecondBoss => Phase == XumiPhase.NextTrial ? Action : null;
    public ScreenPoint? ReturnAfterSettlement => Phase == XumiPhase.Settled ? Action : null;
    public bool StartTrial(XumiTrial trial, TouchLoop touch) =>
        StartPoint(trial) is { } start && Tap(start, touch);

    internal ScreenPoint? StartPoint(XumiTrial trial) =>
        Phase == XumiPhase.Setup && Trial == trial && Difficulty is 1 or 2 or 3 &&
        First == XumiLead.Filled && Second == XumiLead.Filled && !MissingWeapon ? Action : null;

    public bool Tap(ScreenPoint point, TouchLoop touch) =>
        new GameScreen(Frame, GameScene.Unknown).TapAt(point, touch, holdMs: 55);
}

internal sealed class XumiVision : IDisposable
{
    private static readonly Rect Title = new(82, 0, 238, 88);
    private static readonly ScreenPoint Return = new(47, 40);
    private readonly Dictionary<string, Mat> templates = new(StringComparer.Ordinal);
    private readonly Mat gray = new();
    private readonly Mat scores = new();

    public XumiVision(string assets)
    {
        foreach (string file in Directory.EnumerateFiles(Path.Combine(assets, "xumi"), "*.png").Concat(
            new[] { "guide-next", "guide-prev" }.Select(name => Path.Combine(assets, "daily-cleanup", name + ".png"))))
        {
            var template = Cv2.ImRead(file, ImreadModes.Grayscale);
            if (template.Empty())
            {
                template.Dispose();
                throw new InvalidDataException($"须弥幻境模板无效 {file}。");
            }
            templates.Add(Path.GetFileNameWithoutExtension(file), template);
        }
    }

    public XumiScreen Read(FrameStamp frame, Mat rgba, bool hall)
    {
        Cv2.CvtColor(rgba, gray, ColorConversionCodes.RGBA2GRAY);
        if (RelayVisible(rgba))
            return new(frame, XumiPhase.Relay);
        if (Match("team-score-confirm-message", new(518, 337, 324, 68)) is not null &&
            Match("equipment-confirm-title", new(585, 252, 109, 62)) is not null)
            return new(frame, XumiPhase.ScoreReset);
        if (Match("result-complete", new(205, 148, 230, 159)) is not null &&
            Match("result-total", new(82, 393, 124, 52)) is not null)
        {
            if (Match("result-return", new(765, 601, 250, 67)) is not null)
                return new(frame, XumiPhase.Settled, new(890, 635));
            if (Match("result-unplayed", new(437, 354, 95, 47)) is not null &&
                Match("result-next", new(878, 603, 183, 66)) is not null)
                return new(frame, XumiPhase.NextTrial, new(976, 635));
        }
        if (Match("fangcun-setup", Title) is not null || Match("daqian-setup", Title) is not null)
        {
            var trial = Match("fangcun-setup", Title) is not null ? XumiTrial.Fangcun : XumiTrial.Daqian;
            bool missing = Match("start-failed", new(285, 234, 257, 50)) is not null &&
                Match("start-no-weapon", new(615, 234, 392, 50)) is not null;
            XumiLead first = Lead(rgba, 561, 564), second = Lead(rgba, 562, 647);
            int? difficulty = null;
            Rect[] labels = [new(924, 171, 90, 30), new(1038, 171, 88, 30), new(1144, 171, 97, 30)];
            for (int i = 0; i < labels.Length; i++)
                if (Fraction(rgba, labels[i], static p => p.Item0 > 178 && p.Item1 > 150 && p.Item1 > p.Item2 + 20) > .12)
                {
                    if (difficulty is not null)
                    {
                        difficulty = null;
                        break;
                    }
                    difficulty = i + 1;
                }
            var start = Fraction(rgba, new(970, 615, 27, 39),
                static p => p.Item0 > 215 && p.Item1 > 153 && p.Item2 < 140) > .55
                ? Match("setup-start", new(989, 600, 208, 68)) : null;
            return new(frame, XumiPhase.Setup, start, Return, Trial: trial, First: first,
                Second: second, Difficulty: difficulty, MissingWeapon: missing);
        }
        bool lobby = Match("lobby-title", Title) is not null;
        if (lobby || Match("lobby-overlay", Title) is not null)
        {
            if (GuideBand(122, 128) && GuideBand(590, 600))
                return new(frame, XumiPhase.Guide, Match("guide-next", new(900, 540, 360, 105)) ??
                    (Match("guide-prev", new(600, 540, 340, 105)) is not null ? new(640, 100) : null));
            if (Match("tasks-title", new(550, 85, 178, 65)) is not null &&
                Match("tasks-close", new(1040, 86, 79, 64)) is { } close)
                return new(frame, XumiPhase.Tasks, Back: close);
            if (lobby && Match("lobby-daily", new(1050, 68, 110, 43)) is not null)
                return new(frame, XumiPhase.Lobby, new(1104, 52), Return,
                    Match("fangcun-entry", new(232, 507, 84, 52)) is not null ? new(330, 355) : null,
                    Match("daqian-entry", new(965, 508, 84, 52)) is not null ? new(965, 355) : null);
        }
        if (Match("team-title", new(91, 0, 234, 78)) is not null ||
            Match("team-overlay", new(91, 0, 234, 78)) is not null)
        {
            XumiEditor editor = Match("roster-fixed", new(519, 105, 242, 43)) is not null ? XumiEditor.FixedRoster :
                Match("roster-own", new(463, 107, 180, 45)) is not null &&
                Match("roster-own-discard", new(298, 566, 155, 62)) is not null ? XumiEditor.OwnRoster : XumiEditor.Team;
            return new(frame, XumiPhase.ManualTeam, Editor: editor);
        }
        if (Match("equipment-title", Title) is not null || Match("equipment-title-dim", Title) is not null)
        {
            XumiEditor? editor = Match("equipment-confirm-message", new(450, 336, 375, 71)) is not null &&
                Match("equipment-confirm-save", new(700, 489, 222, 75)) is not null ? XumiEditor.EquipmentSave :
                Match("equipment-equip", new(1085, 542, 99, 59)) is not null &&
                Match("equipment-cancel", new(1085, 623, 99, 55)) is not null ? XumiEditor.EquipmentDetail :
                Match("equipment-save", new(1017, 645, 186, 66)) is not null ? XumiEditor.Equipment :
                new[] { 211, 345, 495, 628 }.Any(y => new[] { 253, 378 }.Any(x =>
                    TargetEdge(x - 46, y) && TargetEdge(x + 46, y))) ? XumiEditor.EquipmentTarget : null;
            return new(frame, XumiPhase.ManualTeam, Editor: editor);
        }
        if (hall)
            return new(frame, XumiPhase.Hall, Match("hall-entry", new(110, 108, 1170, 128)) is { } found
                ? new(found.X, 400) : null);
        return new(frame, XumiPhase.Unknown);

        bool GuideBand(int top, int bottom)
        {
            for (int y = top; y < bottom; y++)
                if (Fraction(rgba, new(0, y, rgba.Width, 1), static p =>
                    p.Item0 > 200 && p.Item1 > 110 && p.Item0 - p.Item2 > 70) >= .7) return true;
            return false;
        }

        bool TargetEdge(int center, int y)
        {
            int top = y - 25, height = Math.Min(640, y + 26) - top;
            for (int x = center - 5; x <= center + 5; x++)
                if (Fraction(rgba, new(x, top, 1, height), static p => p.Item0 >= 200 && p.Item1 >= 185 &&
                    p.Item2 >= 105 && p.Item0 - p.Item2 >= 12 && p.Item1 - p.Item2 >= 6) >= .8) return true;
            return false;
        }
    }

    private ScreenPoint? Match(string name, Rect bounds)
    {
        Mat template = templates[name];
        if (template.Width > bounds.Width || template.Height > bounds.Height)
            return null;
        using var region = new Mat(gray, bounds);
        Cv2.MatchTemplate(region, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double best, out _, out Point at);
        if (best < .94)
            return null;
        using var patch = new Mat(region, new Rect(at, template.Size()));
        return Cv2.Norm(patch, template, NormTypes.L1) / template.Total() <= 28
            ? new(bounds.X + at.X + template.Width / 2, bounds.Y + at.Y + template.Height / 2) : null;
    }

    private static XumiLead Lead(Mat frame, int x, int y)
    {
        Rect bounds = new(x - 23, y - 22, 51, 41);
        double white = Fraction(frame, bounds, static p => Min(p) > 222);
        double blue = Fraction(frame, bounds, static p => p.Item2 > 170 && p.Item2 - p.Item0 > 40 && p.Item1 > 108);
        if (white > .2 && blue > .35)
            return XumiLead.Empty;
        double dark = Fraction(frame, bounds, static p => Max(p) < 85);
        double neutral = Fraction(frame, bounds, static p => Max(p) - Min(p) < 42);
        if (white >= .19 || blue >= .36 || dark >= .75 || !(dark > .10 || dark > .04 && neutral > .50))
            return XumiLead.Unknown;
        using var roi = new Mat(frame, bounds);
        using var gray = new Mat();
        Cv2.CvtColor(roi, gray, ColorConversionCodes.RGBA2GRAY);
        Cv2.MeanStdDev(gray, out _, out Scalar deviation);
        return deviation.Val0 > 25 ? XumiLead.Filled : XumiLead.Unknown;
    }

    public static bool RelayVisible(Mat frame)
    {
        (int Left, int Right)[] glyphs = [(8, 49), (53, 94), (99, 137), (143, 182), (186, 227), (232, 268)];
        foreach (var (left, right) in glyphs)
            if (Fraction(frame, new(500 + left, 44, right - left, 57), Lime) is <= .17 or >= .43)
                return false;
        foreach (int gap in new[] { 51, 97, 140, 184, 229 })
            if (Fraction(frame, new(500 + gap, 44, 1, 57), Lime) > .15)
                return false;
        return Fraction(frame, new(610, 689, 60, 28), static p => Min(p) > 215) > .17 &&
            Fraction(frame, new(586, 688, 21, 31), static p => Max(p) < 50) > .9;

        static bool Lime(Vec4b p) => p.Item0 >= 150 && p.Item1 >= 205 && p.Item2 < 140 &&
            p.Item1 - p.Item0 >= 15 && p.Item0 - p.Item2 >= 58;
    }

    private static unsafe double Fraction(Mat frame, Rect area, Func<Vec4b, bool> match)
    {
        int found = 0;
        for (int y = area.Y; y < area.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)frame.Ptr(y);
            for (int x = area.X; x < area.Right; x++)
                if (match(row[x])) found++;
        }
        return found / (double)(area.Width * area.Height);
    }

    private static int Min(Vec4b p) => Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
    private static int Max(Vec4b p) => Math.Max(p.Item0, Math.Max(p.Item1, p.Item2));
    public void Dispose()
    {
        foreach (var template in templates.Values)
            template.Dispose();
        scores.Dispose();
        gray.Dispose();
    }
}
