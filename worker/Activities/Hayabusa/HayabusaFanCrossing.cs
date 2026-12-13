namespace Ninja3Worker;

internal enum HayabusaCrossing { Unclear, StayBelow, FlipUp, FlipDown }

internal sealed class HayabusaFanCrossing
{
    private readonly record struct Front(long At, double Distance, int Count);
    private Front? upper, lower;

    public HayabusaCrossing Read(RopePosition player, IReadOnlyList<HayabusaObject> attacks, long now)
    {
        double upperDistance = double.PositiveInfinity, lowerDistance = double.PositiveInfinity;
        int upperCount = 0, lowerCount = 0;
        bool upperBlocked = false, lowerBlocked = false, upperAtCrossing = false;
        foreach (var attack in attacks)
        {
            var body = attack.Body;
            if (attack.Kind != "slash") continue;
            bool high = body.Top < player.Rope && body.Bottom <= player.Rope + 34;
            bool low = body.Top >= player.Rope + 3;
            if (body.Right >= player.X - 340 && body.Left <= player.X + 360)
            {
                upperBlocked |= high;
                lowerBlocked |= low;
            }
            upperAtCrossing |= high && body.Right >= player.X - 36 && body.Left <= player.X + 160;
            // The verified formations come from the right. Compare the wave's leading edge,
            // even when adjacent crescents cannot be matched individually between frames.
            if (body.Right < player.X || body.Left > player.X + 560) continue;
            // A fan can pass entirely above a standing player. Only its occupied lane warrants a down-flip.
            if (high && (player.Below || body.Bottom + 24 >= player.Y))
            {
                upperDistance = Math.Min(upperDistance, body.Left - player.X);
                upperCount++;
            }
            else if (low)
            {
                lowerDistance = Math.Min(lowerDistance, body.Left - player.X);
                lowerCount++;
            }
        }

        bool upperNear = Approaching(ref upper, upperDistance, upperCount, grouped: false);
        bool lowerNear = Approaching(ref lower, lowerDistance, lowerCount, grouped: true);
        if (!player.Below)
            return player.Grounded && upperNear && !lowerBlocked ? HayabusaCrossing.FlipDown : HayabusaCrossing.Unclear;
        if (upperNear && !lowerNear || lowerNear && upperAtCrossing) return HayabusaCrossing.StayBelow;
        if (lowerNear && !upperBlocked) return HayabusaCrossing.FlipUp;
        return HayabusaCrossing.Unclear;

        bool Approaching(ref Front? previous, double distance, int count, bool grouped)
        {
            if (count == 0) return false;
            var old = previous;
            previous = new(now, distance, count);
            if (old is not { } seen || (grouped ? Math.Min(seen.Count, count) : Math.Max(seen.Count, count)) < 2)
                return false;
            double seconds = (now - seen.At) / (double)System.Diagnostics.Stopwatch.Frequency;
            if (seconds is < .015 or > .23 || distance < -20) return false;
            double speed = (seen.Distance - distance) / seconds;
            return speed is >= 350 and <= 2450 && distance <= 30 + .34 * speed;
        }
    }

    public void Reset() => upper = lower = null;
}
