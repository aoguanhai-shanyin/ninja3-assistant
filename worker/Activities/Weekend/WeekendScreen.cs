using OpenCvSharp;

namespace Ninja3Worker;

internal enum WeekendPhase { Unknown, Hall, Introduction, Lobby, Tasks, Ranking, Spectator, Summary, Ready, Race, Respawn, Relay, Finish, Result, Reward, ResultProfile }

internal readonly record struct WeekendScreen(FrameStamp Frame, WeekendPhase Phase, WeekendScores Scores,
    bool CurrentLayout = false, bool ControlsVisible = false, bool Obscured = false, bool LastStampVisible = false, bool LegacyStartVisible = false,
    bool GroundSlideVisible = false)
{
    internal bool PressedStartVisible { get; init; }
    public bool HasMatchButton => CurrentLayout ? PressedStartVisible || Scores.Has("start-current") : LegacyStartVisible || Scores.Has("match");
    public bool DailyClaimed => Scores.Count(CurrentLayout ? "claimed-current" : "claimed") + (LastStampVisible ? 1 : 0) >= 5;
    public bool CanClaim => CurrentLayout ? Scores.Has("claim-all-current") : Scores.Count("claim") > Scores.Count("claimed");
    public ScreenPoint? ContinueAfterRace => Phase switch
    {
        WeekendPhase.Finish => new(640, 680),
        WeekendPhase.Result => new(1145, 681),
        WeekendPhase.ResultProfile => new(1166, 88),
        WeekendPhase.Summary => new(640, 667),
        WeekendPhase.Spectator => new(540, 570),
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
    private Mat? pressedStart;
    private long controlsMissingSince;
    private bool inRace;
    private FrameStamp? lastVisibleRace;
    internal Mat UprightGray => controls.PreparedMatcher.Gray;

    internal bool HasGroundSlide() => controls.Match("battle-slide") is not null;

    public WeekendScreen Read(FrameStamp stamp, Mat rgba, bool checkLanding = true, bool startingRace = false)
    {
        Mat gray = controls.PrepareUprightGray(rgba);
        WeekendScores scores = model.ReadCourse(stamp, gray, inRace);
        var previous = lastVisibleRace;
        lastVisibleRace = null;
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
            // The jump glyph proves the HUD is live. Only landing decisions need
            // the slide template as well. Keep it as a fallback when the glyph fades.
            bool jump = HasJumpGlyph(rgba, requireBacking: startingRace);
            bool grounded = (checkLanding || !jump) && HasGroundSlide();
            bool visible = jump || grounded || controls.Match("battle-jump") is not null ||
                controls.Match("battle-down") is not null;
            if (visible) lastVisibleRace = stamp;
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
            HasCurrentRaceStart(scores, rgba) ? (WeekendPhase.Lobby, true) :
            scores.Has("tasks") ? (WeekendPhase.Tasks, false) :
            scores.Has("home") ? (WeekendPhase.Lobby, false) :
            scores.Has("hall") ? (WeekendPhase.Hall, false) : (WeekendPhase.Unknown, false);
        // Bridge a faded marker only after a confirmed race. A recovered frame
        // cannot authorize another one, and all controls come from this image.
        if (phase == WeekendPhase.Unknown && previous is { } live &&
            stamp.Generation == live.Generation && stamp.Sequence > live.Sequence &&
            stamp.CapturedAt > live.CapturedAt && stamp.CapturedAt - live.CapturedAt <= Qpc.Milliseconds(350) &&
            !scores.Has("standings") && HasLiveCourseHud(rgba) &&
            !HasRaceAdmission(rgba) && !IsRaceLoadingGrid(rgba) && !HasPressedStart(rgba))
        {
            inRace = true;
            return new(stamp, WeekendPhase.Race, scores, ControlsVisible: true, Obscured: Smoke(rgba),
                GroundSlideVisible: checkLanding && HasGroundSlide());
        }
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
        Share(rgba, new(400, 27, 29, 32), static p => Minimum(p) > 220, step: 2) is > .17 and < .42 &&
        Share(rgba, new(1180, 6, 88, 67), static p =>
            p.Item0 > 175 && p.Item1 > 120 && p.Item2 < 80, step: 2) > .19 &&
        Share(rgba, new(1040, 662, 205, 46), static p =>
            p.Item2 > 120 && p.Item2 > p.Item0 + 20 && p.Item1 > p.Item0 + 15, step: 2) > .60;

    // The GPU graph can report start-current on a black loading frame. A cyan
    // background also precedes the button. Require its fill and both dark edges.
    internal static bool HasCurrentRaceStart(WeekendScores scores, Mat rgba) =>
        scores.Has("start-current") && HasStartFrame(rgba);

    private static bool HasStartFrame(Mat rgba) =>
        Share(rgba, new(875, 655, 220, 40), static p =>
            p.Item2 > 155 && p.Item2 > p.Item0 + 32 && p.Item1 > p.Item0 + 30, step: 4) > .55 &&
        Share(rgba, new(876, 638, 224, 10), static p => Maximum(p) < 95, step: 2) > .08 &&
        Share(rgba, new(876, 700, 224, 10), static p => Maximum(p) < 95, step: 2) > .08;

    // A missed queue request can leave the button at its 90% pressed scale.
    // Use only the button that was just tapped, never a generic blue rectangle.
    internal void RememberStartButton(WeekendScreen lobby)
    {
        if (lobby.PressedStartVisible) return;
        pressedStart?.Dispose();
        pressedStart = null;
        if (!lobby.CurrentLayout) return;
        using var button = new Mat(UprightGray, new Rect(849, 634, 295, 80));
        pressedStart = new Mat();
        Cv2.Resize(button, pressedStart, new Size(), .9, .9, InterpolationFlags.Area);
    }

    internal bool HasPressedStart(Mat rgba)
    {
        if (pressedStart is null || !HasStartFrame(rgba)) return false;
        using var area = new Mat(UprightGray, new Rect(850, 630, 294, 90));
        using var matches = new Mat();
        Cv2.MatchTemplate(area, pressedStart, matches, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(matches, out _, out double score, out _, out _);
        return score >= .70;
    }

    internal static bool HasDailyRewardNotice(Mat rgba) =>
        Share(rgba, new(1024, 12, 12, 12), static p =>
            p.Item0 > 190 && p.Item1 < 110 && p.Item2 < 95 && p.Item0 > p.Item1 + 140) > .60;

    internal static bool HasEmptyTaskSlot(Mat rgba) =>
        Share(rgba, new(947, 5, 94, 93), static p => p.Item2 is > 100 and < 205 &&
            p.Item2 > p.Item1 + 21 && p.Item1 > p.Item0 + 19, step: 2) > .985 &&
        Share(rgba, new(1074, 72, 82, 29), static p => Minimum(p) > 207, step: 2) is > .12 and < .28 &&
        Share(rgba, new(1171, 74, 90, 28), static p => Minimum(p) > 207, step: 2) is > .11 and < .28;

    internal static ScreenPoint? ReadRaceRecoveryExit(Mat rgba) =>
        HasRaceResultProfile(rgba) ? new(1166, 88) :
        HasRaceResultLayout(rgba) ? new(1145, 681) : null;

    // Detect the roster divider and outlined confirmation independently of the
    // animated result artwork and the per-place points shown in the roster.
    private static bool HasRaceResultLayout(Mat rgba) =>
        GoldShare(rgba, new(1080, 655, 130, 4)) > .65 &&
        GoldShare(rgba, new(1080, 667, 130, 25)) > .60 &&
        Share(rgba, new(1065, 650, 165, 3), static p => Minimum(p) > 210, step: 1) > .50 &&
        GoldShare(rgba, new(936, 160, 6, 425)) > .40;

    internal static bool HasResultConfirm(WeekendScores scores, Mat rgba) =>
        scores.Has("result") || HasRaceResultLayout(rgba);

    // Profile overlays dim the results. Require the selected profile tab, the inset panel,
    // the white X and the dimmed confirmation button peeking out under the panel.
    internal static bool HasRaceResultProfile(Mat rgba) =>
        Share(rgba, new(85, 128, 30, 58), static p =>
            p.Item2 > p.Item0 + 12 && p.Item0 is > 42 and < 95 && p.Item1 is > 60 and < 112, step: 3) > .8 &&
        GoldShare(rgba, new(335, 70, 115, 38)) > .68 &&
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
        Share(rgba, new(615, 690, 50, 24), static p => Minimum(p) > 215) > .15 &&
        Share(rgba, new(500, 40, 290, 62), static p => p.Item1 >= 180 && p.Item1 - p.Item0 > 18 &&
            p.Item1 - p.Item2 > 72) > .06;

    // Preserve the strict 45% threshold on the same 4-pixel grid. Stop as
    // soon as even a completely gray remainder cannot change the decision.
    internal static bool Smoke(Mat rgba)
    {
        const int step = 4, columns = 700 / step, samples = columns * (380 / step);
        int remaining = samples, needed = samples * 45 / 100 + 1;
        var rows = rgba.AsRows<Vec4b>();
        for (int y = 200; y < 580; y += step)
        {
            var row = rows[y];
            for (int x = 300; x < 1000; x += step)
            {
                var p = row[x];
                int low = Minimum(p), high = Maximum(p);
                if (low > 45 && high < 230 && high - low < 18) needed--;
            }
            if (needed <= 0) return true;
            remaining -= columns;
            if (needed > remaining) return false;
        }
        return false;
    }

    // The starting surf alone can fill the white-pixel quota before any
    // buttons appear. Once racing, bright effects can cover the dark disk.
    internal static bool HasJumpGlyph(Mat rgba, bool requireBacking = false)
    {
        var button = new Rect(1060, 598, 63, 59);
        return Share(rgba, button, static p => Minimum(p) > 210) > .13 &&
            (!requireBacking || Share(rgba, button, static p => Maximum(p) < 120, step: 2) >= .35);
    }

    private static bool HasLiveCourseHud(Mat rgba)
    {
        if (RaceSprings.ProgressX(rgba) == 0 || !HasJumpGlyph(rgba, requireBacking: true))
            return false;
        // Sample the white progress line and its darker edges together. A
        // screen-wide flash can cover both the line and the jump glyph.
        var rows = rgba.AsRows<Vec4b>();
        var above = rows[57];
        var line = rows[62];
        var below = rows[67];
        int hits = 0;
        for (int x = 540; x < 840; x += 3)
            if (Minimum(line[x]) >= 245 && Minimum(above[x]) < 205 && Minimum(below[x]) < 205)
                hits++;
        return hits >= 75;
    }

    internal static double Share(Mat image, Rect bounds, Func<Vec4b, bool> predicate, int step = 1)
    {
        int count = 0, checkedPixels = 0;
        var rows = image.AsRows<Vec4b>();
        for (int y = bounds.Y; y < bounds.Bottom; y += step)
        {
            var row = rows[y];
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
        pressedStart?.Dispose();
        stampMatches.Dispose();
        controls.Dispose();
    }
}
