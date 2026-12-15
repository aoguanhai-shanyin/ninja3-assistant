using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal enum HayabusaMove { Wait, FlipUp, FlipDown, Jump, Drop, Weapon, Roll, RecoverRope, DodgeFlash }

internal readonly record struct HayabusaAdvice(HayabusaMove Move, ScreenPoint? Point = null, bool AllowsSkill = false);
internal readonly record struct HayabusaFlashResponse(HayabusaMove? Move, string Reason,
    double StayClearance, double? MoveClearance);

internal sealed class HayabusaGuidance(string assets) : IDisposable
{
    private readonly Mat gray = new();
    private readonly HayabusaBoards boards = new(assets);
    private readonly HayabusaBoardDodge dodge = new();
    private readonly HayabusaFanCrossing fanCrossing = new();
    private readonly HayabusaAimedShuriken aimedShuriken = new();
    private readonly HayabusaMeteorVision meteor = new();
    private readonly HayabusaFrameMotion motion = new();
    private int confirmedFrames;
    private readonly HayabusaTracks tracker = new();
    private long generation;
    private long? lastPlayerImage;
    private double playerInterval;
    private (double X, double Y)? lastPlayer;
    private double vx;
    private double vy;
    private long lastMove;
    private int jumps;
    private bool? pendingBelow;
    private long groundedSince;
    private long lastJump;
    private long ropeMismatchSince, lastRopeRecovery;
    private (int Height, long SeenAt)? lastRope;
    private readonly HayabusaWeapons weapons = new(readTrainingCountdown: true, allowSecondStage: true);
    internal bool RetryUnspentWeapons { set => weapons.RetryUnspent = value; }
    internal bool IsWeaponRetry(ScreenPoint point) => weapons.RetryOffer == point;
    private long lastThreat;
    private Task<bool>? emergencyPress;
    internal ScreenPoint? EmergencyWeapon { get; private set; }
    public HayabusaBoard? Formation { get; private set; }
    public RopePosition? PlayerPosition { get; private set; }
    public double? PlayerVerticalVelocity { get; private set; }
    public HayabusaFlashResponse? FlashResponse { get; private set; }
    public int? RopeHeight(FrameStamp frame) => lastRope is { } seen && seen.SeenAt == frame.CapturedAt ? seen.Height : null;

    public HayabusaAdvice Evaluate(GameScreen screen, Mat image, bool rgba, bool bossHud,
        ScreenPoint? firstWeapon = null, bool rightUp = false, bool reserveWeapons = false, Mat? learnedPolicyGray = null)
    {
        EmergencyWeapon = null;
        PlayerPosition = null;
        PlayerVerticalVelocity = null;
        FlashResponse = null;
        FrameStamp stamp = screen.Frame;
        if (generation != stamp.Generation)
        {
            Reset();
            generation = stamp.Generation;
        }
        if (screen.Attacks is null)
        {
            confirmedFrames = 0;
            motion.Reset();
            dodge.Suspend(stamp.CapturedAt);
            ResetTracking();
            Formation = null;
            return default;
        }
        bool moving = motion.Observe(image, stamp.CapturedAt);
        var fallingFire = learnedPolicyGray is null ? meteor.Update(stamp with { CapturedAt = motion.ChangedAt }, image, rgba) : null;
        ScreenPoint? weapon = bossHud ? weapons.Observe(image, firstWeapon, stamp.CapturedAt) : null;
        confirmedFrames = moving && bossHud ? Math.Min(3, confirmedFrames + 1) : 0;
        if (learnedPolicyGray is null) Cv2.CvtColor(image, gray, rgba ? ColorConversionCodes.RGBA2GRAY : ColorConversionCodes.BGR2GRAY);
        var frameGray = learnedPolicyGray ?? gray;
        int? ropeHeight = FindRope(frameGray);
        if (!ropeHeight.HasValue && lastRope is { } seen &&
            stamp.CapturedAt > seen.SeenAt &&
            stamp.CapturedAt - seen.SeenAt <= Qpc.Milliseconds(180))
            ropeHeight = FindDimRopeNear(frameGray, seen.Height);
        if (ropeHeight is not { } rope)
        {
            dodge.Suspend(stamp.CapturedAt);
            ResetPlayerMotion();
            Formation = null;
            return default;
        }
        lastRope = (rope, stamp.CapturedAt);
        var visible = screen.Attacks.Where(item =>
        {
            double x = (item.Body.Left + item.Body.Right) / 2, y = (item.Body.Top + item.Body.Bottom) / 2;
            return (x >= 130 || y >= 360) && y <= Math.Min(575, rope + 150);
        }).ToArray();
        Formation = boards.Read(stamp, rope, visible);
        // Attack tracks have their own timestamps. A missing player or touch HUD
        // must not make previously measured projectiles look stationary again.
        var tracks = tracker.Update(visible, stamp.CapturedAt, motion.ChangedAt);
        if (!bossHud || screen.Player is not { } body)
        {
            if (learnedPolicyGray is null && lastPlayer is { } recent)
                fanCrossing.Read(new(recent.X, rope, rope, false, false), visible, stamp.CapturedAt);
            dodge.Suspend(stamp.CapturedAt);
            ResetPlayerMotion();
            return default;
        }
        double x = (body.Left + body.Right) / 2, y = (body.Top + body.Bottom) / 2;
        double height = y - rope;
        if (lastPlayerImage != motion.ChangedAt)
        {
            playerInterval = lastPlayerImage is { } prior
                ? Stopwatch.GetElapsedTime(prior, motion.ChangedAt).TotalSeconds : 0;
            if (playerInterval is <= 0 or > .35) ResetPlayerMotion();
            if (lastPlayer is { } position)
            {
                vx = Math.Clamp((x - position.X) / playerInterval, -250, 250);
                // Arena camera movement shifts both the sprite and the rope.
                vy = Math.Clamp((height - position.Y) / playerInterval, -1000, 1000);
            }
            lastPlayer = (x, height);
            lastPlayerImage = motion.ChangedAt;
        }
        bool below = y > rope;
        // The button changes before the sprite crosses the rope. Wait for agreement
        // so a proposed Jump cannot send the same physical button as an early FlipUp.
        if (confirmedFrames < 3 || Math.Abs(y - rope) < 10 || rightUp != below)
        {
            if (learnedPolicyGray is not null) return default;
            fanCrossing.Read(new(x, y, rope, false, false), visible, stamp.CapturedAt);
            dodge.Suspend(stamp.CapturedAt);
            groundedSince = 0;
            if (confirmedFrames >= 3 && !rightUp && y - rope >= 20)
            {
                if (ropeMismatchSince == 0) ropeMismatchSince = stamp.CapturedAt;
                if (stamp.CapturedAt - ropeMismatchSince >= Qpc.Milliseconds(220) &&
                    (lastRopeRecovery == 0 || stamp.CapturedAt - lastRopeRecovery >= Qpc.Milliseconds(900)))
                    return new(HayabusaMove.RecoverRope, new(1090, 630));
            }
            else ropeMismatchSince = 0;
            return default;
        }
        ropeMismatchSince = 0;
        bool airborne = !below && (rope - y > 85 || playerInterval <= .2 && Math.Abs(vy * playerInterval) >= 5 && Math.Abs(vy) > 120);
        bool grounded = !airborne && StandingOnRope(body, rope);
        long now = stamp.CapturedAt;
        if (!grounded) groundedSince = 0;
        else if (groundedSince == 0) groundedSince = now;
        if (below || groundedSince != 0 && now - groundedSince >= Qpc.Milliseconds(60) && now - lastJump > Qpc.Milliseconds(220))
            jumps = 0;
        var usable = tracks.Where(track => track.Hits >= 2 && Math.Abs(track.Vx) <= 6000 && Math.Abs(track.Vy) <= 6000 &&
            !IsSpriteUnderFan(track, body, vx, vy, visible)).ToArray();
        var positionOnRope = new RopePosition(x, y, rope, airborne, grounded);
        if (reserveWeapons && usable.Length != 0 &&
            EstimateMotion(positionOnRope, vx, vy, usable, HayabusaMove.Wait, .18).Clearance < .9)
        {
            // One press per continuous threat. A canceled touch can be retried while it is still urgent.
            if (now - lastThreat > Qpc.Milliseconds(350)) emergencyPress = null;
            lastThreat = now;
            if (emergencyPress is null || emergencyPress.IsCompleted && emergencyPress is not { IsCompletedSuccessfully: true, Result: true })
                EmergencyWeapon = weapon;
        }
        PlayerPosition = positionOnRope;
        PlayerVerticalVelocity = vy;
        FlashResponse = AssessFlash(positionOnRope, vx, vy, usable);
        if (learnedPolicyGray is not null) return default;
        var aimedMove = aimedShuriken.Read(stamp with { CapturedAt = motion.ChangedAt }, image, rgba, positionOnRope,
            screen.Attacks, usable, vx, vy);
        var fan = fanCrossing.Read(positionOnRope, visible, now);
        var proposal = dodge.Observe(Formation, positionOnRope, usable, now, jumps);
        bool canFlipUp = true;
        if (below)
        {
            // The measured meteor heads supplement the crossing check, without changing board recognition.
            var crossing = fallingFire is null || fallingFire.Count == 0 ? usable : usable.Where(track => track.Object.Kind != "blackfire" ||
                !fallingFire.Any(head => Math.Abs(head.X - track.X) < 60 && Math.Abs(head.Y - track.Y) < 35))
                .Concat(fallingFire).ToArray();
            canFlipUp = fan != HayabusaCrossing.StayBelow && HayabusaBoardDodge.CanFlipUp(positionOnRope, crossing);
            if (proposal == HayabusaMove.FlipUp && !canFlipUp) proposal = null;
        }
        if (pendingBelow != below && pendingBelow is not null && now - lastMove < Qpc.Milliseconds(350))
            return default;
        pendingBelow = null;
        if (now - lastMove < Qpc.Milliseconds(160))
            return default;
        if ((grounded || below) && visible.Any(attack => attack.HeldLightning))
        {
            var response = below ? HayabusaMove.Wait : HayabusaMove.FlipDown;
            var others = tracks.Where(track => !track.Object.HeldLightning).ToArray();
            if (EstimateMotion(positionOnRope, vx, vy, others, response, .42).Clearance >= 1.15)
                return below ? default : Advise(response);
        }
        if (grounded && jumps == 0 && !dodge.Active && ShouldJumpFirePair(positionOnRope, vx, vy, usable))
            return Advise(HayabusaMove.Jump);
        if (aimedMove is { } escape && (escape != HayabusaMove.Jump || jumps < 4)) return Advise(escape);
        if (fan == HayabusaCrossing.FlipUp && canFlipUp) return Advise(HayabusaMove.FlipUp);
        if (fan == HayabusaCrossing.FlipDown && Estimate(HayabusaMove.FlipDown, .32).Clearance >= 1.15)
            return Advise(HayabusaMove.FlipDown);
        var baseline = Estimate(HayabusaMove.Wait);
        if (proposal is null && dodge.Active && Estimate(HayabusaMove.Wait, .24).Clearance >= 1.15)
            return default;
        var suggested = proposal is { } movement ? Estimate(movement) : default;
        if (proposal is { } safeMove && baseline.Clearance >= 1.2 && suggested.Clearance >= 1.2 && suggested.Exposure <= .02)
            return Advise(safeMove);
        if (baseline.Clearance < 1.2)
        {
            List<HayabusaMove> options = [];
            if (below)
            {
                if (canFlipUp) options.Add(HayabusaMove.FlipUp);
                options.Add(HayabusaMove.Roll);
            }
            else
            {
                if (grounded || airborne) options.Add(airborne ? HayabusaMove.Drop : HayabusaMove.FlipDown);
                if (jumps < 4) options.Add(HayabusaMove.Jump);
            }
            if (options.Count == 0) return default;
            var assessments = options.Select(move => (Move: move, Score: Estimate(move))).ToArray();
            var safest = assessments.MaxBy(item => item.Score.Value);
            if (proposal is { } preferred && suggested.Value >= safest.Score.Value - .04 && suggested.Value > baseline.Value + .02)
                return Advise(preferred);
            if (safest.Score.Value > baseline.Value + .02)
                return Advise(safest.Move);
        }
        else if (!reserveWeapons && baseline.Clearance >= 1.5 && weapon is { } strike &&
            Formation?.Id.EndsWith("_transition", StringComparison.Ordinal) != true &&
            stamp.CapturedAt - lastMove >= Qpc.Milliseconds(350))
            return new(HayabusaMove.Weapon, strike);
        return new(HayabusaMove.Wait, AllowsSkill: (grounded || below) && baseline.Clearance >= 1.5 && !dodge.Active &&
            Formation?.Id.EndsWith("_transition", StringComparison.Ordinal) != true);

        static HayabusaAdvice Advise(HayabusaMove move) =>
            new(move, move is HayabusaMove.Jump or HayabusaMove.FlipUp ? new(1090, 630) : new(190, 630));

        (double Clearance, double Value, double Exposure) Estimate(HayabusaMove move, double horizon = .6) =>
            EstimateMotion(positionOnRope, vx, vy, usable, move, horizon);
    }

    internal static bool StandingOnRope(PlayerBody body, int rope)
    {
        double centerHeight = rope - (body.Top + body.Bottom) / 2;
        // A tall sprite can touch the rope with its feet while its center is 60 px above it.
        return centerHeight is >= 10 and <= 55 ||
            centerHeight is > 55 and <= 85 && Math.Abs(rope - body.Bottom) <= 12;
    }

    internal static bool IsSpriteUnderFan(HayabusaTrack track, PlayerBody player, double vx, double vy, HayabusaObject[] visible)
    {
        if (track.Object.Kind != "shuriken" || track.Object.Body.Overlap(player) < .40 ||
            Math.Abs(track.Vx - vx) >= 180 || Math.Abs(track.Vy - vy) >= 180) return false;
        // During an overhead fan the detector can also box the player as a shuriken.
        // Only discard a body-sized, co-moving box when three blades are grouped above the player.
        double clearAbove = (player.Top + player.Bottom) / 2 - 24;
        var high = visible.Where(item => item.Kind == "slash" && item.Body.Bottom < clearAbove)
            .Select(item => (item.Body.Left + item.Body.Right) / 2).Order().ToArray();
        for (int i = 2; i < high.Length; i++)
            if (high[i] - high[i - 2] <= 65) return true;
        return false;
    }

    internal static bool ShouldJumpFirePair(RopePosition player, double vx, double vy, HayabusaTrack[] tracks)
    {
        // The two fire bolts spread on launch, then converge. Their initial vertical speeds
        // can predict a clear middle lane even though the upper bolt will reach the standing player.
        foreach (var upper in tracks)
        {
            if (!Closing(upper) || upper.Y > player.Y || player.Y - upper.Y > upper.Object.Body.Height / 2 + 24)
                continue;
            foreach (var lower in tracks)
            {
                if (!Closing(lower) || upper.Vx * lower.Vx <= 0 || lower.Y <= player.Rope ||
                    Math.Abs(lower.Y - player.Rope - 34) > lower.Object.Body.Height / 2 + 24 ||
                    Math.Abs(lower.X - upper.X) > 65)
                    continue;
                var lanes = tracks.Select(t => t.Id == upper.Id || t.Id == lower.Id ? t with { Vy = 0 } : t).ToArray();
                var jump = EstimateMotion(player, vx, vy, lanes, HayabusaMove.Jump, .6);
                var wait = EstimateMotion(player, vx, vy, lanes, HayabusaMove.Wait, .6);
                if (wait.Clearance < 1.2 && jump.Clearance >= 1.2) return true;
            }
        }
        return false;

        bool Closing(HayabusaTrack t) => t.Object.Kind == "fire" && t.Hits >= 2 &&
            t.Object.Body.Width >= 1.5 * t.Object.Body.Height && Math.Abs(t.Vx) >= 500 &&
            (player.X - t.X) / t.Vx - (t.Object.Body.Width / 2 + 18) / Math.Abs(t.Vx) is >= .14 and <= .60;
    }

    internal static HayabusaFlashResponse? AssessFlash(RopePosition player, double vx, double vy,
        HayabusaTrack[] tracks)
    {
        var flash = tracks.Where(track => track.Object.Kind == "flash" && track.Hits >= 2 &&
            Math.Abs(track.Vx) <= 6000 && Math.Abs(track.Vy) <= 6000).ToArray();
        if (flash.Length == 0 || !player.Below && player.Airborne == player.Grounded) return null;
        var stay = EstimateMotion(player, vx, vy, flash, HayabusaMove.Wait, .32);
        if (stay.Clearance >= 1.2) return new(HayabusaMove.Wait, "already-safe", stay.Clearance, null);
        HayabusaMove[] candidates = player.Below ? [HayabusaMove.FlipUp] : player.Airborne ? [HayabusaMove.Drop] :
            [HayabusaMove.Jump, HayabusaMove.FlipDown];
        var best = candidates.Select(action => (Move: action, Score: EstimateMotion(player, vx, vy, flash, action, .32)))
            .MaxBy(item => item.Score.Clearance);
        bool safer = best.Score.Clearance >= 1.2 && best.Score.Clearance > stay.Clearance + .02;
        return new(safer ? best.Move : null, safer ? player.Below ? "below" : player.Airborne ? "airborne" : "grounded" :
            "unsafe-response", stay.Clearance, best.Score.Clearance);
    }

    internal static (double Clearance, double Value, double Exposure) EstimateMotion(RopePosition player,
        double vx, double vy, HayabusaTrack[] tracks, HayabusaMove move, double horizon)
    {
        double clearance = 3, exposure = 0;
        double x = player.X;
        for (int step = 1; step <= 18; step++)
        {
            double t = .06 + (horizon - .06) * step / 18;
            double px = x + vx * Math.Min(t, .15);
            double py = PredictMotionY(player, vy, move, t);
            double overlap = 0;
            foreach (HayabusaTrack track in tracks)
            {
                double dx = Math.Abs(track.X + track.Vx * t - px) / (track.Object.Body.Width / 2 + 18);
                double dy = Math.Abs(track.Y + track.Vy * t - py) / (track.Object.Body.Height / 2 + 24);
                double distance = Math.Max(dx, dy);
                clearance = Math.Min(clearance, distance);
                overlap = Math.Max(overlap, Math.Max(0, 1 - distance));
            }
            exposure += overlap / 18;
        }
        return (clearance, -exposure + .05 * clearance - (move == HayabusaMove.Jump ? .04 : move == HayabusaMove.Wait ? 0 : .02), exposure);
    }

    internal static double PredictMotionY(RopePosition player, double vy, HayabusaMove move, double seconds)
    {
        double y = player.Y, elapsed = seconds - .06;
        int rope = player.Rope;
        return move switch
        {
            HayabusaMove.Jump => Math.Max(90, Math.Min(rope - 32, y - 650 * elapsed + 700 * elapsed * elapsed)),
            HayabusaMove.Drop => Math.Min(rope - 32, y + 1200 * elapsed),
            HayabusaMove.Roll => y + 35 * Math.Max(0, 1 - Math.Abs(elapsed - .12) / .18),
            HayabusaMove.FlipUp => y + (rope - 34 - y) * Math.Min(1, elapsed / .18),
            HayabusaMove.FlipDown => y + (rope + 34 - y) * Math.Min(1, elapsed / .18),
            _ => !player.Below && player.Airborne ? Math.Min(rope - 32, y + vy * seconds + 700 * seconds * seconds) : y
        };
    }

    public void Accepted(HayabusaAdvice advice, FrameStamp frame, Task<bool>? pressed = null)
    {
        if (advice.Move == HayabusaMove.Weapon)
        {
            if (advice.Point is { } point)
            {
                weapons.Accepted(point, pressed);
                if (EmergencyWeapon == point) emergencyPress = pressed ?? Task.FromResult(true);
            }
            return;
        }
        lastMove = frame.CapturedAt;
        if (advice.Move == HayabusaMove.RecoverRope)
        {
            lastRopeRecovery = lastMove;
            return;
        }
        dodge.Accepted(advice.Move, frame.CapturedAt);
        if (advice.Move == HayabusaMove.Jump)
        {
            jumps = Math.Min(4, jumps + 1);
            lastJump = lastMove;
        }
        if (advice.Move is HayabusaMove.FlipUp or HayabusaMove.FlipDown)
            pendingBelow = advice.Move == HayabusaMove.FlipDown;
    }

    public void Reset()
    {
        PlayerPosition = null;
        PlayerVerticalVelocity = null;
        FlashResponse = null;
        ResetTracking();
        confirmedFrames = 0;
        motion.Reset();
        boards.Reset();
        dodge.Reset();
        fanCrossing.Reset();
        Formation = null;
        lastMove = jumps = 0;
        lastJump = 0;
        lastThreat = 0;
        EmergencyWeapon = null;
        emergencyPress = null;
        ropeMismatchSince = lastRopeRecovery = 0;
        weapons.Reset();
    }

    private void ResetTracking()
    {
        ResetPlayerMotion();
        tracker.Reset();
        meteor.Reset();
        pendingBelow = null;
        lastRope = null;
    }

    private void ResetPlayerMotion()
    {
        lastPlayerImage = null;
        playerInterval = 0;
        ropeMismatchSince = 0;
        lastPlayer = null;
        vx = vy = 0;
        groundedSince = 0;
    }

    internal static unsafe int? FindRope(Mat gray)
    {
        Span<double> rows = stackalloc double[365];
        Span<double> smooth = stackalloc double[365];
        for (int i = 0; i < rows.Length; i++)
        {
            byte* scan = (byte*)gray.Ptr(i + 190);
            int dark = 0;
            for (int x = 130; x < 1150; x++)
                if (scan[x] < 32)
                    dark++;
            rows[i] = dark / 1020d;
        }
        smooth.Clear();
        for (int i = 0; i < rows.Length; i++)
            for (int j = Math.Max(0, i - 2); j <= Math.Min(rows.Length - 1, i + 2); j++)
                smooth[i] += rows[j] / 5;
        int best = 12;
        double edge = 0;
        for (int i = 12; i < rows.Length - 12; i++)
        {
            double contrast = smooth[i] - (smooth[i - 10] + smooth[i + 10]) / 2;
            if (contrast > edge)
                (best, edge) = (i, contrast);
        }
        return smooth[best] >= .6 && edge >= .38 ? best + 190 : FindVisibleRopeSegment(gray);
    }

    internal static unsafe int? FindDimRopeNear(Mat gray, int previousY)
    {
        int? height = null;
        int best = 0, previousSupport = -1;
        for (int y = Math.Max(202, previousY - 52); y <= Math.Min(542, previousY + 52); y++)
        {
            byte* above = (byte*)gray.Ptr(y - 8);
            byte* center = (byte*)gray.Ptr(y);
            byte* below = (byte*)gray.Ptr(y + 8);
            int total = 0;
            for (int left = 130; left <= 910; left += 260)
            {
                int support = 0;
                for (int x = left; x < left + 240; x += 5)
                    if (center[x] <= 35 && Math.Min(above[x], below[x]) - center[x] >= 10) support++;
                if (support < 33)
                {
                    total = 0;
                    break;
                }
                total += support;
            }
            if (total == 0) continue;
            if (previousSupport >= 0 && y - previousSupport > 6) return null;
            previousSupport = y;
            if (total > best)
                (height, best) = (y, total);
        }
        return height;
    }

    private static unsafe int? FindVisibleRopeSegment(Mat gray)
    {
        // Skill effects often cover the right half. Require a narrow horizontal line in several left-side regions.
        int stride = checked((int)gray.Step());
        int? best = null;
        int bestSupport = 0;
        for (int y = 202; y <= 542; y++)
        {
            byte* row = (byte*)gray.Ptr(y - 2);
            int regions = 0;
            int support = 0;
            for (int left = 140; left < 440; left += 60)
            {
                int columns = 0;
                for (int x = left; x < left + 60; x += 3)
                {
                    int center = SumColumn(row + x, stride);
                    if (center >= 105 * 5) continue;
                    int above = SumColumn(row - 10 * stride + x, stride);
                    int below = SumColumn(row + 10 * stride + x, stride);
                    if (Math.Min(above, below) - center >= 23 * 5)
                        columns++;
                }
                if (columns >= 12) regions++;
                support += columns;
            }
            if (regions >= 3 && support > bestSupport)
            {
                best = y;
                bestSupport = support;
            }
        }
        return best;

        static int SumColumn(byte* row, int stride) =>
            row[0] + row[stride] + row[2 * stride] + row[3 * stride] + row[4 * stride];
    }

    public void Dispose()
    {
        meteor.Dispose();
        gray.Dispose();
    }
}
