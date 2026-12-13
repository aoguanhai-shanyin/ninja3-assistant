using System.Diagnostics;

namespace Ninja3Worker;

internal sealed class HayabusaTracks
{
    private readonly Dictionary<int, (HayabusaTrack Track, long Measured, long Seen)> recent = [];
    private HayabusaTrack[] visible = [];
    private long lastImage;
    private int nextId;

    public HayabusaTrack[] Update(IReadOnlyList<HayabusaObject> detections, long now, long? imageAt = null)
    {
        long measured = imageAt ?? now;
        if (imageAt.HasValue && measured == lastImage && now > measured)
        {
            // MuMu can deliver the same rendered image several times. It confirms visibility, not zero speed.
            if (now - measured >= Qpc.Milliseconds(250)) return [];
            foreach (var item in visible)
                recent[item.Id] = (item, measured, now);
            return visible;
        }
        lastImage = measured;
        foreach (int id in recent.Where(t => measured <= t.Value.Measured || now - t.Value.Seen > Qpc.Milliseconds(180) ||
                     measured - t.Value.Measured >= Qpc.Milliseconds(250))
                     .Select(t => t.Key).ToArray())
            recent.Remove(id);
        var observations = detections.Select(item => new HayabusaTrack(0, item,
            (item.Body.Left + item.Body.Right) / 2, (item.Body.Top + item.Body.Bottom) / 2, 0, 0, 1)).ToArray();
        List<(double Distance, int Id, int Index)> pairs = [];
        foreach (var (track, prior, _) in recent.Values)
        {
            double dt = Stopwatch.GetElapsedTime(prior, measured).TotalSeconds;
            for (int i = 0; i < observations.Length; i++)
            {
                var observed = observations[i];
                if (track.Object.Kind != observed.Object.Kind) continue;
                double distance = double.Hypot(observed.X - track.X - track.Vx * dt, observed.Y - track.Y - track.Vy * dt);
                if (distance <= 45 + 1000 * dt ||
                    distance <= 45 + 2800 * dt && SameFireLane(track, observed))
                    pairs.Add((distance, track.Id, i));
            }
        }
        pairs.Sort();
        HashSet<int> used = [];
        foreach (var (_, id, index) in pairs)
        {
            var observed = observations[index];
            if (observed.Id != 0 || !used.Add(id)) continue;
            var (track, prior, _) = recent[id];
            double dt = Stopwatch.GetElapsedTime(prior, measured).TotalSeconds;
            observations[index] = observed with { Id = id, Hits = track.Hits + 1,
                Vx = .6 * (observed.X - track.X) / dt + .4 * track.Vx,
                Vy = .6 * (observed.Y - track.Y) / dt + .4 * track.Vy };
        }
        for (int i = 0; i < observations.Length; i++)
        {
            if (observations[i].Id == 0) observations[i] = observations[i] with { Id = ++nextId };
            recent[observations[i].Id] = (observations[i], measured, now);
        }
        return visible = observations;
    }

    private static bool SameFireLane(HayabusaTrack previous, HayabusaTrack next)
    {
        // A launched pair can accelerate together. Extend its reach only along the established lane.
        var a = previous.Object.Body;
        var b = next.Object.Body;
        return previous.Object.Kind == "fire" && previous.Hits >= 2 &&
            a.Width >= 1.5 * a.Height && b.Width >= 1.5 * b.Height &&
            Math.Abs(previous.Vx) >= 200 && Math.Abs(previous.Vx) > 2 * Math.Abs(previous.Vy) &&
            (next.X - previous.X) * previous.Vx > 0 &&
            Math.Abs(next.Y - previous.Y) <= Math.Clamp(Math.Min(a.Height, b.Height) / 2, 16, 32);
    }

    public void Reset()
    {
        recent.Clear();
        visible = [];
        lastImage = 0;
    }
}
