using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class RaceBlades
{
    internal static bool IsCaveRow(Mat rgba, int progress) => FirstEdge(rgba, progress) != 0;

    internal static int FirstEdge(Mat rgba, int progress)
    {
        if (progress is < 444 or > 457 || rgba.Width != FrameLoop.Width ||
            rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return 0;
        var rows = rgba.AsRows<Vec4b>();

        // The first row rises behind the right jump control on the last launch.
        // At this height the second blade can be hidden, but blades 1, 3 and 4
        // are already visible. Do not release the walk on a marker alone.
        if (progress <= 446)
            for (int y = 536; y <= 696; y += 4)
            {
                var middle = rows[y];
                for (int x = 900; x <= 1028; x += 2)
                    if (BehindJump(middle, x) && BehindJump(rows[y - 16], x + 2) &&
                        BehindJump(rows[y + 16], x - 2))
                        return x;
            }

        // Measure the nearest matching blade ahead. A cleared row cannot
        // retrigger from the left side of the screen.
        if (progress < 445) return 0;
        int nearest = 0;
        for (int y = 344; y <= 568; y += 8)
        {
            var middle = rows[y];
            int end = nearest == 0 ? 1050 : nearest - 2;
            for (int x = 492; x <= end; x += 2)
                if (ThreeEdges(middle, x) && ThreeEdges(rows[y - 16], x + 2) &&
                    ThreeEdges(rows[y + 16], x - 2))
                {
                    nearest = x;
                    break;
                }
        }
        return nearest;
    }

    private static bool BehindJump(ReadOnlySpan<Vec4b> row, int x) =>
        Edge(row, x) && Edge(row, x + 158) && Edge(row, x + 237);

    // Five blades per row, 79 px apart. Three aligned silver faces with a
    // dark right edge suffice while the other two are still off screen.
    private static bool ThreeEdges(ReadOnlySpan<Vec4b> row, int x) =>
        Edge(row, x) && Edge(row, x + 79) && Edge(row, x + 158);

    private static bool Edge(ReadOnlySpan<Vec4b> row, int x) =>
        Silver(row[x]) && Silver(row[x + 2]) && Maximum(row[x + 10]) < 56 && Maximum(row[x + 12]) < 56;

    private static bool Silver(Vec4b p) => Minimum(p) > 180 && Maximum(p) - Minimum(p) <= 25;
}

// Each group of five blades needs its own jump. Continuous jumps start the
// next arc in the clear stretch, putting the landing on the following row.
internal sealed class RaceBladeApproach
{
    private long lastSeen, launched;
    private int lastEdge, takeoff;
    internal bool Active => lastSeen != 0;
    internal bool WantsJump { get; private set; }

    internal bool Read(Mat rgba, int progress, long at, bool visible, bool grounded)
    {
        WantsJump = false;
        if (Active && at <= lastSeen) return true;
        if (!visible || progress is < 444 or > 457)
        {
            // A brief lost marker may inhibit a slide, never launch a jump.
            if (Active && at - lastSeen <= Qpc.Milliseconds(350)) return true;
            Reset();
            return false;
        }
        if (Active && at - lastSeen > Qpc.Milliseconds(2000)) Reset();
        int edge = RaceBlades.FirstEdge(rgba, progress);
        if (edge == 0) return Active;

        // A new row enters from the right. On sparse captures its first visible
        // blade can already be close, with the progress pointer four pixels on.
        if (launched != 0 && at - launched >= Qpc.Milliseconds(700) &&
            (progress >= takeoff + 4 || edge >= 840 &&
                (edge - lastEdge >= 220 || at - lastSeen >= Qpc.Milliseconds(350))))
            launched = 0;
        lastSeen = at;
        lastEdge = edge;
        // The last spring is falling rapidly. The other two rows are approached
        // on foot. Wait for the slide glyph and a leading blade inside x740.
        WantsJump = launched == 0 && (progress <= 447 || grounded && edge <= 740);
        return true;
    }

    internal void Submitted(int progress, long at)
    {
        launched = at;
        takeoff = progress;
        WantsJump = false;
    }

    internal void Reset()
    {
        lastSeen = launched = 0;
        lastEdge = takeoff = 0;
        WantsJump = false;
    }
}
