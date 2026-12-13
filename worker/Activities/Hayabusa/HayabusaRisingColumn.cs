namespace Ninja3Worker;

internal readonly record struct HayabusaRisingCue(bool Prepare = false, long FirstJumpAt = 0, double TimeScale = 1)
{
    public static bool Ready(GameScreen screen) =>
        screen.DodgeControls is { RightUp: false } && screen.PlayerPosition is { Grounded: true, Below: false };

    public HayabusaMove? Preparation(GameScreen screen)
    {
        if (!Prepare) return null;
        if (Ready(screen)) return HayabusaMove.Wait;
        return screen.DodgeControls is { RightUp: true } && screen.PlayerPosition is { Below: true }
            ? HayabusaMove.FlipUp : null;
    }
}

// Form three grows from below the rope, then releases its lowest star first.
internal sealed class HayabusaRisingColumn
{
    private long generation, lastSeen, firstLow, leadAt;
    private double leadX;
    private bool rising, spent, mirror;

    public HayabusaRisingCue Read(GameScreen screen)
    {
        var frame = screen.Frame;
        long now = frame.CapturedAt;
        if (frame.Generation != generation || now - lastSeen > Qpc.Milliseconds(280))
        {
            rising = spent = false;
            firstLow = leadAt = 0;
        }
        generation = frame.Generation;
        if (screen.RopeHeight is not { } rope || screen.Attacks is not { } attacks) return default;
        if (firstLow == 0)
        {
            if (screen.Player is not { } body) return default;
            mirror = (body.Left + body.Right) / 2 > 640;
        }
        int count = 0;
        double top = 500, bottom = -500, lowX = double.PositiveInfinity;
        var heads = new List<(double X, double Dy)>();
        bool otherAttack = false;
        foreach (var attack in attacks)
        {
            var b = attack.Body;
            double x = (b.Left + b.Right) / 2, y = (b.Top + b.Bottom) / 2;
            if (x < 135 && y < 255) continue;
            if (mirror) x = 1280 - x;
            double dy = y - rope;
            if (attack.Kind != "shuriken")
            {
                otherAttack |= x is > 175 and < 780 && Math.Abs(dy) < 170;
                continue;
            }
            if (x is >= 958 and <= 1030)
            {
                count++;
                top = Math.Min(top, dy);
                bottom = Math.Max(bottom, dy);
            }
            else if (x is > 130 and < 950)
            {
                heads.Add((x, dy));
                if (dy is >= 27 and <= 140) lowX = Math.Min(lowX, x);
            }
        }
        if (count == 0) return default;
        lastSeen = now;
        if (spent) return default;
        if (firstLow == 0 && count <= 2 && top >= -30 && bottom >= -5 && heads.Count == 0)
            firstLow = now;
        if (firstLow == 0 || now - firstLow > Qpc.Milliseconds(2800)) return default;
        if (count >= 3 && top <= -85 && bottom >= 25) rising = true;
        if (!rising || otherAttack) return default;
        if (!double.IsFinite(lowX)) return new(Prepare: heads.Count == 0);
        if (leadAt == 0)
        {
            leadAt = now;
            leadX = lowX;
            return new(Prepare: lowX > 735);
        }
        // A second star must trail the leader one lane higher. Wait for real
        // displacement, so duplicate screenshots cannot establish the speed.
        double seconds = (now - leadAt) / (double)System.Diagnostics.Stopwatch.Frequency;
        if (seconds is < .16 or > .75 || leadX - lowX < 180 ||
            !heads.Any(s => s.X - lowX is > 65 and < 175 && s.Dy is > -40 and < 26) ||
            screen.Player is not { } player) return new(Prepare: lowX > 735);
        double speed = (leadX - lowX) / seconds;
        double px = (player.Left + player.Right) / 2;
        if (mirror) px = 1280 - px;
        // Teacher frames 4060–4066 move from x894 to x711 in 200 ms.
        // At the first jump the lowest head is 44 px in front of the player.
        double lead = (lowX - px - 44) / speed;
        if (speed is < 580 or > 1500 || lead is < .055 or > .55) return default;
        spent = true;
        return new(false, now + Qpc.Milliseconds((int)Math.Round(lead * 1000)), 915 / speed);
    }
}
