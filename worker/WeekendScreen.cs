using OpenCvSharp;

namespace Ninja3Worker;

internal enum WeekendPhase { Unknown, Hall, Introduction, Lobby, Tasks, Ranking, Spectator, Summary, Ready, Race, Respawn, Relay, Finish, Result, Standings, Reward }

internal readonly record struct WeekendScreen(FrameStamp Frame, WeekendPhase Phase, WeekendScores Scores,
    bool CurrentLayout = false, bool ControlsVisible = false, bool Obscured = false, bool LastStampVisible = false)
{
    public bool DailyClaimed => Scores.Count(CurrentLayout ? "claimed-current" : "claimed") + (LastStampVisible ? 1 : 0) >= 5;
    public bool CanClaim => CurrentLayout ? Scores.Has("claim-all-current") : Scores.Count("claim") > Scores.Count("claimed");
    public ScreenPoint? ContinueAfterRace => Phase switch
    {
        WeekendPhase.Finish => new(640, 680),
        WeekendPhase.Result => new(1145, 681),
        WeekendPhase.Standings => new(1245, 173),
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
    private int hiddenFrames;

    public WeekendScreen Read(FrameStamp stamp, Mat rgba)
    {
        WeekendScores scores = model.Read(stamp, rgba, rgba: true);
        WeekendPhase phase = scores.Has("finish") ? WeekendPhase.Finish :
            scores.Has("result") ? WeekendPhase.Result :
            scores.Has("standings") ? WeekendPhase.Standings :
            scores.Has("spectate-back") ? WeekendPhase.Spectator :
            scores.Has("summary-return") ? WeekendPhase.Summary : WeekendPhase.Unknown;
        if (phase != WeekendPhase.Unknown)
            return new(stamp, phase, scores);
        if (XumiVision.RelayVisible(rgba) || GreenRelay(rgba))
            return new(stamp, WeekendPhase.Relay, scores);
        if (scores.Has("race-marker-current") || scores.Has("race-distance") || scores.Has("race-effect"))
        {
            GameScreen scene = controls.ReadUpright(stamp, rgba);
            bool obscured = Smoke(rgba);
            bool visible = scene.Jump is not null || HasJumpGlyph(rgba);
            hiddenFrames = !visible && !obscured ? hiddenFrames + 1 : 0;
            return new(stamp, hiddenFrames >= 2 ? WeekendPhase.Respawn : WeekendPhase.Race, scores,
                ControlsVisible: visible, Obscured: obscured);
        }
        hiddenFrames = 0;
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
