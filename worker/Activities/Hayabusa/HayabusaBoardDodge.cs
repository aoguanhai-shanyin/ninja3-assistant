namespace Ninja3Worker;

internal readonly record struct HayabusaTrack(int Id, HayabusaObject Object, double X, double Y,
    double Vx, double Vy, int Hits);

internal readonly record struct RopePosition(double X, double Y, int Rope, bool Airborne, bool Grounded)
{
    public bool Below => Y > Rope;
}

internal sealed class HayabusaBoardDodge
{
    private sealed record Step(HayabusaMove Move, RopePosition Origin, bool Advance, long At);
    private readonly HashSet<int> waveIds = [];
    private readonly HashSet<int> cycleIds = [];
    private readonly HashSet<int> descended = [];
    private readonly HashSet<int> lateIds = [];
    private long? epoch;
    private long? retiredEpoch;
    private HayabusaRecipe? recipe;
    private Step? proposal;
    private Step? pending;
    private long lastSeen;
    private long lastAccepted;
    private int stage;
    private int wave;
    private bool late;
    private bool done;
    private bool awaitNextWave;
    private bool chainReady;
    private bool clearedLateWave;
    private long quietSince;
    private float maxProgress;
    public bool Active { get; private set; }

    public void Reset()
    {
        if (Active)
            retiredEpoch = epoch;
        epoch = null;
        recipe = null;
        pending = proposal = null;
        lastSeen = lastAccepted = quietSince = 0;
        stage = wave = 0;
        Active = late = done = awaitNextWave = chainReady = clearedLateWave = false;
        maxProgress = 0;
        waveIds.Clear();
        cycleIds.Clear();
        lateIds.Clear();
        descended.Clear();
    }

    public void Suspend(long now)
    {
        proposal = null;
        if (now < lastSeen || now - lastSeen > Qpc.Milliseconds(350))
            Reset();
    }

    public HayabusaMove? Observe(HayabusaBoard? formation, RopePosition player, HayabusaTrack[] tracks,
        long now, int jumps)
    {
        proposal = null;
        if (lastSeen != 0 && (now <= lastSeen || now - lastSeen > Qpc.Milliseconds(350)))
            Reset();
        if (formation is not { } board || !HayabusaRecipe.Catalog.TryGetValue(board.Id, out var known) ||
            known.Phase != board.Phase || board.Confidence < .72 || board.Margin < .04 ||
            now < board.ConfirmedAt || now - board.ConfirmedAt > Qpc.Milliseconds(350))
        {
            Reset();
            return null;
        }
        if (epoch != board.Epoch)
        {
            Reset();
            recipe = known;
            epoch = board.Epoch;
            late = retiredEpoch == epoch || !float.IsFinite(board.Progress) || board.Progress > .45f;
        }
        lastSeen = now;
        if (pending is { } committed)
        {
            if (Confirmed(committed, player, now))
            {
                pending = null;
                chainReady = true;
                if (committed.Advance)
                    Advance();
            }
            else
            {
                if (now - committed.At > Qpc.Milliseconds(650))
                    Reset();
                return null;
            }
        }
        if (done || lastAccepted != 0 && now - lastAccepted < Qpc.Milliseconds(160))
            return null;

        var visible = tracks.Where(t => t.Hits >= 2 && known.Kinds.Contains(t.Object.Kind)).ToArray();
        var incoming = Incoming(known.Pattern, visible, player);
        var nearby = incoming.Select(item => item.Track.Id).ToHashSet();
        if (nearby.Count > 0)
        {
            if (!waveIds.Overlaps(nearby))
            {
                wave++;
                waveIds.Clear();
            }
            waveIds.UnionWith(nearby);
        }
        else if (!visible.Any(track => waveIds.Contains(track.Id)))
            waveIds.Clear();
        foreach (var track in visible)
            if (track.Object.Kind == "fire" && track.Vy > 25 && track.Y > player.Rope + 10)
                descended.Add(track.Id);

        if (!Active)
        {
            if (!board.Onset && nearby.Count == 0)
                return null;
            Active = chainReady = true;
            late |= board.Progress > .45f;
        }
        if (late)
        {
            maxProgress = Math.Max(maxProgress, board.Progress);
            if (visible.Length == 0)
            {
                if (quietSince == 0) quietSince = now;
                clearedLateWave |= now - quietSince >= Qpc.Milliseconds(120);
                return null;
            }
            bool newRound = clearedLateWave && nearby.Count > 0 && visible.All(t => !lateIds.Contains(t.Id)) &&
                maxProgress >= .65f && board.Progress is >= 0 and <= .25f && now - board.ConfirmedAt <= Qpc.Milliseconds(100);
            quietSince = 0;
            clearedLateWave = false;
            lateIds.UnionWith(visible.Select(t => t.Id));
            if (!newRound)
                return Gap(preferJump: false);
            retiredEpoch = null;
            late = false;
            stage = 0;
            wave = 1;
            descended.Clear();
            cycleIds.Clear();
            waveIds.Clear();
            waveIds.UnionWith(nearby);
            chainReady = true;
            awaitNextWave = false;
        }
        if (awaitNextWave)
        {
            if (nearby.Count == 0 || cycleIds.Overlaps(nearby)) return null;
            awaitNextWave = false;
            cycleIds.Clear();
            chainReady = true;
        }
        switch (known.Pattern)
        {
            case BoardPattern.LateTriple when wave < 3 || descended.Count < 2:
            case BoardPattern.FirstGapThenFlip when wave <= 1:
            case BoardPattern.Gap:
            case BoardPattern.DepthGap:
                return Gap(preferJump: false);
            case BoardPattern.GapJump:
            case BoardPattern.TrackingGap:
                return Gap(preferJump: true);
        }
        if (nearby.Count == 0 && !chainReady)
            return null;
        BoardIntent intent = known.Pattern == BoardPattern.Orbit && wave >= 3 ? BoardIntent.Below : known.Steps[stage];
        if (known.Pattern == BoardPattern.Tracking && intent is BoardIntent.Below or BoardIntent.Roll &&
            (incoming.Length == 0 || incoming[0].Eta > .34))
            return null;
        cycleIds.UnionWith(nearby);
        if (known.Pattern == BoardPattern.TwoJumps && intent == BoardIntent.Jump && !player.Below && !player.Grounded)
            return Move(BoardIntent.Land, advance: false);
        return Move(intent, advance: true);

        HayabusaMove? Gap(bool preferJump)
        {
            if (incoming.Length == 0) return null;
            var intent = player.Below ? BoardIntent.Above :
                preferJump || incoming[0].Track.Y >= player.Rope - 45 ? jumps < 4 ? BoardIntent.Jump : BoardIntent.Land :
                BoardIntent.Below;
            return Move(intent, advance: false);
        }

        HayabusaMove? Move(BoardIntent target, bool advance)
        {
            if (target == BoardIntent.Above && !player.Below || target == BoardIntent.Below && player.Below ||
                target == BoardIntent.Land && player.Grounded)
            {
                if (advance) Advance();
                return null;
            }
            HayabusaMove? movement = target switch
            {
                BoardIntent.Above => HayabusaMove.FlipUp,
                BoardIntent.Land or BoardIntent.Jump when player.Below => HayabusaMove.FlipUp,
                BoardIntent.Land when player.Airborne => HayabusaMove.Drop,
                BoardIntent.Jump when jumps < 4 => HayabusaMove.Jump,
                BoardIntent.Roll when player.Below => HayabusaMove.Roll,
                BoardIntent.Below or BoardIntent.Roll when player.Airborne => HayabusaMove.Drop,
                BoardIntent.Below or BoardIntent.Roll when player.Grounded => HayabusaMove.FlipDown,
                _ => null
            };
            if (movement is { } requested)
            {
                if (requested == HayabusaMove.FlipUp && !CanFlipUp(player, tracks))
                    return null;
                bool completes = target switch
                {
                    BoardIntent.Roll => requested == HayabusaMove.Roll,
                    BoardIntent.Land => requested == HayabusaMove.Drop,
                    BoardIntent.Jump => requested == HayabusaMove.Jump,
                    BoardIntent.Below => requested == HayabusaMove.FlipDown,
                    _ => true
                };
                proposal = new(requested, player, advance && completes, now);
            }
            return movement;
        }
    }

    internal static bool CanFlipUp(RopePosition player, HayabusaTrack[] tracks)
    {
        if (!player.Below || tracks.Length == 0)
            return true;

        double stayExposure = 0, flipExposure = 0;
        foreach (var track in tracks)
        {
            if (track.Hits < 2) continue;
            double rx = track.Object.Body.Width / 2 + 18, ry = track.Object.Body.Height / 2 + 24;
            // The flip starts after the input delay, crosses the rope, then settles on the upper side.
            for (int step = 1; step <= 15; step++)
            {
                double elapsed = step * .02, t = .06 + elapsed;
                double horizontal = 1 - Math.Abs(track.X + track.Vx * t - player.X) / rx;
                if (horizontal <= 0) continue;
                double y = track.Y + track.Vy * t;
                double flipY = player.Y + (player.Rope - 34 - player.Y) * Math.Min(1, elapsed / .18);
                double overlap = Math.Max(0, Math.Min(horizontal, 1 - Math.Abs(y - flipY) / ry));
                flipExposure += overlap;
                stayExposure += Math.Max(0, Math.Min(horizontal, 1 - Math.Abs(y - player.Y) / ry));
            }
        }
        return flipExposure == 0 || flipExposure < stayExposure;
    }

    private static (double Eta, HayabusaTrack Track)[] Incoming(BoardPattern pattern, HayabusaTrack[] tracks,
        RopePosition player)
    {
        List<(double Eta, HayabusaTrack Track)> near = [];
        foreach (var track in tracks)
        {
            var body = track.Object.Body;
            if (pattern == BoardPattern.DepthGap && (body.Width is < 18 or > 110 || body.Height is < 8 or > 75))
                continue;
            double rx = Math.Max(12, body.Width / 2 + 22), ry = Math.Max(16, body.Height / 2 + 28);
            double dx = (track.X - player.X) / rx, dy = (track.Y - player.Y) / ry;
            double vx = track.Vx / rx, vy = track.Vy / ry;
            double speed = vx * vx + vy * vy;
            double eta = speed > 0 ? Math.Clamp(-(dx * vx + dy * vy) / speed, 0, .9) : 0;
            if (eta <= .8 && Math.Max(Math.Abs(dx + vx * eta), Math.Abs(dy + vy * eta)) <= 2)
                near.Add((eta, track));
        }
        IEnumerable<(double Eta, HayabusaTrack Track)> relevant = near;
        if (pattern == BoardPattern.MiddleSwords)
            relevant = near.OrderBy(item => Math.Abs(item.Track.Y - player.Rope)).Take(2);
        return relevant.OrderBy(item => item.Eta).ToArray();
    }

    private void Advance()
    {
        if (++stage < recipe!.Steps.Length) return;
        if (recipe.Repeat)
        {
            stage = 0;
            awaitNextWave = true;
            chainReady = false;
        }
        else
            done = true;
    }

    public void Accepted(HayabusaMove move, long now)
    {
        if (proposal is not { } step || step.Move != move || step.At != now) return;
        pending = step;
        lastAccepted = now;
        proposal = null;
    }

    private static bool Confirmed(Step step, RopePosition player, long now) => step.Move switch
    {
        HayabusaMove.FlipUp => !player.Below,
        HayabusaMove.FlipDown => player.Below,
        HayabusaMove.Jump => !player.Below && player.Y < step.Origin.Y - 6,
        HayabusaMove.Drop => step.Origin.Airborne && player.Grounded && now - step.At >= Qpc.Milliseconds(20),
        HayabusaMove.Roll => player.Below && Math.Max(Math.Abs(player.X - step.Origin.X),
            Math.Abs(player.Y - step.Origin.Y)) >= 6,
        _ => false
    };
}
