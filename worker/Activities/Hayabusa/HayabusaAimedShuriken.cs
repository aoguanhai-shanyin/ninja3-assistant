using OpenCvSharp;

namespace Ninja3Worker;

// Stationary stars surround the player before individual stars light up cyan and launch.
internal sealed class HayabusaAimedShuriken
{
    private readonly record struct Star(int X, int Dy, bool Lit, HayabusaObject Object);
    private Star[] older = [], recent = [];
    private FrameStamp sampled;

    internal HayabusaMove? Read(FrameStamp frame, Mat image, bool rgba, RopePosition player,
        IReadOnlyList<HayabusaObject> objects, HayabusaTrack[] tracks, double vx, double vy)
    {
        if (objects.Count < 5) { older = recent = []; return null; }
        var stars = new List<Star>();
        foreach (var obj in objects)
        {
            if (obj.Kind != "shuriken" || obj.Body.Width is < 30 or > 155 || obj.Body.Height is < 12 or > 145) continue;
            int x = (int)Math.Round((obj.Body.Left + obj.Body.Right) / 2);
            int y = (int)Math.Round((obj.Body.Top + obj.Body.Bottom) / 2);
            if (x < 26 || x >= image.Width - 26 || y < 70 || y > Math.Min(image.Height - 20, player.Rope + 140) ||
                x < 140 && y < 260) continue;
            stars.Add(new(x, y - player.Rope, IsLit(image, rgba, x, y), obj));
        }
        long age = frame.CapturedAt - sampled.CapturedAt;
        if (frame.Generation != sampled.Generation || age < 0 || age > Qpc.Milliseconds(350))
            older = recent = [];
        if (recent.Length == 0 || age >= Qpc.Milliseconds(110))
        {
            older = recent;
            recent = stars.ToArray();
            sampled = frame;
        }
        if (!player.Grounded || older.Length < 5 || stars.Count < 5) return null;
        var fixedStars = stars.Where(s => !s.Lit && older.Any(p => !p.Lit &&
            Math.Abs(p.X - s.X) <= 14 && Math.Abs(p.Dy - s.Dy) <= 16)).ToArray();
        if (fixedStars.Length < 4 || !fixedStars.Any(s => s.X < player.X) || !fixedStars.Any(s => s.X > player.X) ||
            fixedStars.Max(s => s.Dy) - fixedStars.Min(s => s.Dy) < 100) return null;

        foreach (var head in stars.Where(s => s.Lit))
        {
            var source = older.Where(s => !s.Lit)
                .MinBy(s => double.Hypot(head.X - s.X, head.Dy - s.Dy));
            double dx = head.X - source.X, dy = head.Dy - source.Dy, distanceX = player.X - head.X;
            if (Math.Abs(dx) is < 8 or > 94 || dx * distanceX <= 0 || Math.Abs(distanceX) is < 80 or > 490 ||
                Math.Abs(dy) > Math.Abs(dx)) continue;
            double slope = dy / dx, headY = player.Rope + head.Dy;
            if (Math.Abs(headY + distanceX * slope - player.Y) > 62) continue;
            // Evaluate slower and faster arrivals along the observed aim line.
            HayabusaTrack slow = Shot(700), fast = Shot(1450);
            var other = tracks.Where(t => t.Object.Kind != "shuriken" ||
                double.Hypot(t.X - head.X, t.Y - headY) > 75).ToArray();
            var jump = Clearance(HayabusaMove.Jump);
            var flip = Clearance(HayabusaMove.FlipDown);
            var best = jump >= flip ? HayabusaMove.Jump : HayabusaMove.FlipDown;
            if (Math.Max(jump, flip) >= 1.2 && Math.Max(jump, flip) > Clearance(HayabusaMove.Wait) + .1)
                return best;

            HayabusaTrack Shot(double speed)
            {
                double horizontal = Math.CopySign(speed, dx);
                // The detector expands around the cyan tail on release. The unlit star
                // supplies its pre-launch size while the current box supplies its location.
                return new(0, source.Object, head.X, headY, horizontal, horizontal * slope, 2);
            }
            double Clearance(HayabusaMove move)
            {
                return Math.Min(Score(other), Math.Min(Score([slow]), Score([fast])));
                double Score(HayabusaTrack[] hazards) =>
                    HayabusaGuidance.EstimateMotion(player, vx, vy, hazards, move, .6).Clearance;
            }
        }
        return null;
    }

    private static unsafe bool IsLit(Mat image, bool rgba, int x, int y)
    {
        int found = 0, channels = image.Channels();
        for (int row = y - 16; row <= y + 16; row += 2)
        {
            byte* p = (byte*)image.Ptr(row) + (x - 24) * channels;
            for (int col = -24; col <= 24; col += 2, p += 2 * channels)
            {
                int b = p[rgba ? 2 : 0], g = p[1], r = p[rgba ? 0 : 2];
                if (b > 205 && g > 195 && r < 85 && Math.Abs(b - g) < 48 && ++found >= 36) return true;
            }
        }
        return false;
    }
}
