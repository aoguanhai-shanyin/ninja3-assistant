using OpenCvSharp;

namespace Ninja3Worker;

internal enum WeekendPhase { Unknown, Hall, Introduction, Lobby, Tasks, Ranking, Spectator, Summary, Ready, Race, Respawn, Relay, Finish, Result, Reward, ResultProfile }

internal readonly record struct WeekendScreen(FrameStamp Frame, WeekendPhase Phase, WeekendScores Scores,
    bool CurrentLayout = false, bool ControlsVisible = false, bool Obscured = false, bool LastStampVisible = false, bool LegacyStartVisible = false,
    bool GroundSlideVisible = false)
{
    public bool HasMatchButton => CurrentLayout ? Scores.Has("start-current") : LegacyStartVisible || Scores.Has("match");
    public bool DailyClaimed => Scores.Count(CurrentLayout ? "claimed-current" : "claimed") + (LastStampVisible ? 1 : 0) >= 5;
    public bool CanClaim => CurrentLayout ? Scores.Has("claim-all-current") : Scores.Count("claim") > Scores.Count("claimed");
    public ScreenPoint? ContinueAfterRace => Phase switch
    {
        WeekendPhase.Finish => new(640, 680),
        WeekendPhase.Result => new(1145, 681),
        WeekendPhase.ResultProfile => new(1166, 88),
        WeekendPhase.Summary => new(640, 667),
        WeekendPhase.Spectator => new(540, 570),
        WeekendPhase.Ranking => new(860, 668),
        _ => null
    };
    public ScreenPoint OpenDailyTasks => CurrentLayout ? new(990, 50) : new(885, 47);
    public ScreenPoint CloseDailyTasks => CurrentLayout ? new(1160, 105) : new(1190, 400);
    public ScreenPoint CollectDailyRewards => CurrentLayout ? new(1110, 680) : new(1055, 679);
    public bool Tap(ScreenPoint point, TouchLoop touch, int finger = 3, int holdMs = 65) =>
        new GameScreen(Frame, GameScene.Unknown).TapAt(point, touch, finger, holdMs);
}

internal sealed class WeekendVision(string assets, WeekendModel model) : IDisposable
{
    private readonly GameScreenReader controls = new(assets);
    private readonly Mat stampMatches = new();
    private long controlsMissingSince;
    private bool inRace;
    internal Mat UprightGray => controls.PreparedMatcher.Gray;

    public WeekendScreen Read(FrameStamp stamp, Mat rgba)
    {
        Mat gray = controls.PrepareUprightGray(rgba);
        WeekendScores scores = model.ReadCourse(stamp, gray, inRace);
        inRace = false;
        WeekendPhase phase = HasRaceResultProfile(rgba) ? WeekendPhase.ResultProfile :
            scores.Has("finish") ? WeekendPhase.Finish :
            HasResultConfirm(scores, rgba) ? WeekendPhase.Result :
            scores.Has("spectate-back") ? WeekendPhase.Spectator :
            scores.Has("summary-return") ? WeekendPhase.Summary : WeekendPhase.Unknown;
        if (phase != WeekendPhase.Unknown)
            return new(stamp, phase, scores);
        if (HasOldRaceLobby(rgba))
            return new(stamp, WeekendPhase.Lobby, scores, LegacyStartVisible: true);
        if (XumiVision.RelayVisible(rgba) || GreenRelay(rgba))
            return new(stamp, WeekendPhase.Relay, scores);
        if (scores.Racing)
        {
            inRace = true;
            bool obscured = Smoke(rgba);
            bool grounded = controls.Match("battle-slide") is not null;
            bool visible = grounded || HasJumpGlyph(rgba) || controls.Match("battle-jump") is not null ||
                controls.Match("battle-down") is not null;
            if (visible || obscured) controlsMissingSince = 0;
            else if (controlsMissingSince == 0) controlsMissingSince = stamp.CapturedAt;
            bool respawning = controlsMissingSince != 0 &&
                stamp.CapturedAt - controlsMissingSince >= Qpc.Milliseconds(350);
            return new(stamp, respawning ? WeekendPhase.Respawn : WeekendPhase.Race, scores,
                ControlsVisible: visible, Obscured: obscured, GroundSlideVisible: grounded);
        }
        controlsMissingSince = 0;
        (phase, bool current) = scores.Has("reward") ? (WeekendPhase.Reward, false) :
            scores.Has("ranking-spectate") ? (WeekendPhase.Ranking, true) :
            scores.Has("intro-go") ? (WeekendPhase.Introduction, true) :
            scores.Has("tasks-current") ? (WeekendPhase.Tasks, true) :
            scores.Has("ready") ? (WeekendPhase.Ready, false) :
            scores.Has("start-current") ? (WeekendPhase.Lobby, true) :
            scores.Has("tasks") ? (WeekendPhase.Tasks, false) :
            scores.Has("home") ? (WeekendPhase.Lobby, false) :
            scores.Has("hall") ? (WeekendPhase.Hall, false) : (WeekendPhase.Unknown, false);
        return new(stamp, phase, scores, current, LastStampVisible:
            phase == WeekendPhase.Tasks && current && HasClippedFifthStamp(rgba, scores));
    }

    internal static bool HasRaceAdmission(Mat rgba)
    {
        // "匹配成功" leaves the lobby button underneath the dialog. The white frame,
        // black sides and bright heading distinguish it without reading a countdown.
        return Share(rgba, new(40, 185, 380, 6), static p => Minimum(p) >= 212, step: 2) >= .27 &&
            Share(rgba, new(40, 532, 380, 8), static p => Minimum(p) >= 212, step: 2) >= .27 &&
            Share(rgba, new(80, 218, 370, 245), static p => Maximum(p) <= 22, step: 12) >= .97 &&
            Share(rgba, new(855, 218, 330, 245), static p => Maximum(p) <= 22, step: 12) >= .92 &&
            Share(rgba, new(573, 204, 132, 34), static p => Minimum(p) >= 190, step: 2) >= .14;
    }

    // Match admission is visible even when the HUD has not arrived yet. Six
    // portrait columns between black bars distinguish it from a loading spinner.
    internal static bool IsRaceLoadingGrid(Mat rgba)
    {
        if (Share(rgba, new(220, 9, 850, 68), static p => Maximum(p) < 24, step: 10) < .97 ||
            Share(rgba, new(228, 585, 810, 105), static p => Maximum(p) < 24, step: 10) < .96)
            return false;
        for (int i = 0; i < 6; i++)
            if (Share(rgba, new(44 + 210 * i, 219, 128, 262), static p => Maximum(p) > 45, step: 9) < .26)
                return false;
        return true;
    }

    // Theme/glare can drop the "竞速" title score. The info diamond,
    // trophy and blue start button remain independent, fixed anchors.
    internal static bool HasOldRaceLobby(Mat rgba) =>
        Share(rgba, new(1180, 6, 88, 67), static p =>
            p.Item0 > 175 && p.Item1 > 120 && p.Item2 < 80, step: 2) > .19 &&
        Share(rgba, new(400, 27, 29, 32), static p => Minimum(p) > 220, step: 2) is > .17 and < .42 &&
        Share(rgba, new(1040, 662, 205, 46), static p =>
            p.Item2 > 120 && p.Item2 > p.Item0 + 20 && p.Item1 > p.Item0 + 15, step: 2) > .60;

    internal static ScreenPoint? ReadRaceRecoveryExit(Mat rgba) =>
        HasRaceResultProfile(rgba) ? new(1166, 88) :
        HasRaceResultLayout(rgba) ? new(1145, 681) : null;

    // Detect the roster divider and outlined confirmation independently of the
    // animated result artwork and the per-place points shown in the roster.
    private static bool HasRaceResultLayout(Mat rgba) =>
        GoldShare(rgba, new(1080, 667, 130, 25)) > .60 &&
        GoldShare(rgba, new(1080, 655, 130, 4)) > .65 &&
        Share(rgba, new(1065, 650, 165, 3), static p => Minimum(p) > 210, step: 1) > .50 &&
        GoldShare(rgba, new(936, 160, 6, 425)) > .40;

    internal static bool HasResultConfirm(WeekendScores scores, Mat rgba) =>
        scores.Has("result") || HasRaceResultLayout(rgba);

    // Profile overlays dim the results. Require the selected profile tab, the inset panel,
    // the white X and the dimmed confirmation button peeking out under the panel.
    internal static bool HasRaceResultProfile(Mat rgba) =>
        GoldShare(rgba, new(335, 70, 115, 38)) > .68 &&
        Share(rgba, new(85, 128, 30, 58), static p =>
            p.Item2 > p.Item0 + 12 && p.Item0 is > 42 and < 95 && p.Item1 is > 60 and < 112, step: 3) > .8 &&
        Share(rgba, new(1138, 64, 56, 50), static p => Minimum(p) > 220, step: 2) is > .18 and < .34 &&
        Share(rgba, new(1080, 671, 130, 23), static p =>
            p.Item0 is > 85 and < 150 && p.Item1 is > 55 and < 125 &&
            p.Item0 - p.Item1 > 12 && p.Item2 < 65, step: 3) > .54;

    private static double GoldShare(Mat rgba, Rect bounds) =>
        Share(rgba, bounds, static p => p.Item0 > 190 && p.Item1 > 130 &&
            p.Item2 < 115 && p.Item0 - p.Item1 > 15, step: 2);

    private bool HasClippedFifthStamp(Mat rgba, WeekendScores scores)
    {
        // Only the first 24 pixels of the fifth "已领取" stamp are visible at the top of the list.
        var stamps = scores.Peaks.Where(peak => peak.Kind == "claimed-current").OrderBy(peak => peak.Bounds.Y).ToArray();
        if (stamps.Length != 4 || stamps[0].Bounds.Y is < 169 or > 180)
            return false;
        for (int i = 1; i < stamps.Length; i++)
            if (stamps[i].Bounds.Y - stamps[i - 1].Bounds.Y is < 104 or > 116)
                return false;
        using var crop = new Mat(rgba, new Rect(950, 602, 185, 40));
        var first = stamps[0].Bounds;
        using var visible = new Mat(rgba, new Rect(first.X, first.Y, first.Width, 24));
        Cv2.MatchTemplate(crop, visible, stampMatches, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(stampMatches, out _, out double score, out _, out _);
        return score >= .94;
    }

    private static bool GreenRelay(Mat rgba) =>
        Share(rgba, new(500, 40, 290, 62), static p => p.Item1 >= 180 && p.Item1 - p.Item0 > 18 &&
            p.Item1 - p.Item2 > 72) > .06 &&
        Share(rgba, new(615, 690, 50, 24), static p => Minimum(p) > 215) > .15;

    private static bool Smoke(Mat rgba) => Share(rgba, new(300, 200, 700, 380), static p =>
        Maximum(p) - Minimum(p) < 18 && Minimum(p) > 45 && Maximum(p) < 230, step: 4) > .45;

    private static bool HasJumpGlyph(Mat rgba) => Share(rgba, new(1060, 598, 63, 59),
        static p => Minimum(p) > 210) > .13;

    internal static unsafe double Share(Mat image, Rect bounds, Func<Vec4b, bool> predicate, int step = 1)
    {
        int count = 0, checkedPixels = 0;
        for (int y = bounds.Y; y < bounds.Bottom; y += step)
        {
            Vec4b* row = (Vec4b*)image.Ptr(y);
            for (int x = bounds.X; x < bounds.Right; x += step)
            {
                checkedPixels++;
                if (predicate(row[x])) count++;
            }
        }
        return count / (double)checkedPixels;
    }

    internal static int Minimum(Vec4b p) => Math.Min(p.Item0, Math.Min(p.Item1, p.Item2));
    internal static int Maximum(Vec4b p) => Math.Max(p.Item0, Math.Max(p.Item1, p.Item2));
    public void Dispose()
    {
        stampMatches.Dispose();
        controls.Dispose();
    }
}
