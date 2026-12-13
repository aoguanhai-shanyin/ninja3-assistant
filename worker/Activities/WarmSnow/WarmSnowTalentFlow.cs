using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class WarmSnowTalentFlow
{
    internal enum ActionKind { Return, Tap, ScrollUp, ScrollDown }
    internal readonly record struct Decision(ActionKind Kind, ScreenPoint? Point = null);
    private enum Phase { Grid, Popup, ConfirmRank, Dismissed }
    internal static readonly ScreenPoint DismissPoint = new(883, 76);
    private readonly HashSet<(int X,int Y)> tried = [];
    private Phase phase;
    private WarmSnowTalentRanks.Node selected;
    private int column, actions;
    private bool top, awaitingView, yielded;

    internal static int ExpectedCount(int column, bool top) => column switch
    {
        0 => top ? 6 : 5,
        1 => 9,
        2 => 8,
        _ => 0
    };

    internal static WarmSnowTalentRanks.Node[] Visible(WarmSnowTalentRanks.Node[] nodes, int column, bool top)
    {
        int[] rows = top ? [145, 272, 398] : [192, 318, 445];
        return nodes.Where(n => n.Column == column && rows.Any(y => Math.Abs(y-n.Point.Y) <= 5))
            .OrderByDescending(n => (n.Point.Y + 30) / 126).ThenBy(n => Math.Abs(n.Point.X - WarmSnowTalentRanks.X[column][1]))
            .ToArray();
    }

    internal Decision Next(GameScreenReader reader, Mat rgba, Action<string> status)
    {
        if (yielded || actions >= 30) return Finish();
        if (phase == Phase.Popup)
        {
            var upgrade = reader.Match("warm-snow/talent-upgrade");
            var cost = upgrade is { } u
                ? reader.Match("warm-snow/talent-cost-soul", new Rect(u.X-48,u.Y-101,85,75))
                : null;
            if (upgrade is { } buy && cost is not null && Selected(rgba, selected))
            {
                phase = Phase.ConfirmRank;
                return Emit(ActionKind.Tap, buy);
            }
            tried.Add((selected.Point.X,selected.Point.Y));
            phase = Phase.Dismissed;
            return Emit(ActionKind.Tap, DismissPoint);
        }

        var nodes = WarmSnowTalentRanks.Read(rgba);
        if (phase == Phase.ConfirmRank)
        {
            var after = nodes.FirstOrDefault(n => n.Column == selected.Column && n.Point.X == selected.Point.X && Math.Abs(n.Point.Y - selected.Point.Y) <= 4);
            if (after.MaxRank != selected.MaxRank || after.Rank != selected.Rank + 1)
            {
                // Never retry an unverified purchase. Dismiss any surviving modal once.
                yielded = true;
                return Emit(ActionKind.Tap, DismissPoint);
            }
            status($"雪落忍界：{new[]{"左","右","中"}[column]}栏天赋已升至 {after.Rank}/{after.MaxRank}。");
            tried.Clear();
            phase = Phase.Grid;
        }
        if (phase == Phase.Dismissed) phase = Phase.Grid;
        if (reader.Match("warm-snow/talent-zero") is not null) return Finish();

        var visible = Visible(nodes, column, top);
        if (visible.Length != ExpectedCount(column, top))
        {
            // Partially loaded, nonstandard scale, or mid-scroll: no guessing and no skipping a column.
            if (awaitingView) return Finish();
            awaitingView = true;
            return Emit(top ? ActionKind.ScrollUp : ActionKind.ScrollDown);
        }
        awaitingView = false;
        var need = visible.Where(n => n.Rank < n.MaxRank).ToArray();
        if (need.Length == 0)
        {
            if (!top)
            {
                top = true;
                tried.Clear();
                return Emit(ActionKind.ScrollUp);
            }
            if (++column >= 3) return Finish();
            top = false;
            tried.Clear();
            return Emit(ActionKind.ScrollDown);
        }
        foreach (var n in need)
        {
            if (tried.Contains((n.Point.X,n.Point.Y))) continue;
            selected = n;
            phase = Phase.Popup;
            return Emit(ActionKind.Tap,n.Point);
        }
        return Finish();
    }

    private static bool Selected(Mat frame, WarmSnowTalentRanks.Node node)
    {
        int x = node.Point.X, y = node.Point.Y;
        int hits = 0;
        foreach (int dx in new[] { -48, 48 })
        for (int py = y-8; py <= y+8; py++)
        for (int px = x+dx-4; px <= x+dx+4; px++)
        {
            var c = frame.At<Vec4b>(py,px);
            bool found = node.Column switch
            {
                0 => c.Item1 >= 190 && c.Item1 - c.Item0 >= 55 && c.Item1 - c.Item2 >= 70,
                1 => c.Item0 >= 220 && c.Item1 >= 144 && c.Item2 <= 107,
                _ => c.Item0 >= 215 && c.Item0 - c.Item1 >= 85 && c.Item0 - c.Item2 >= 70
            };
            if (found && ++hits >= 8) return true;
        }
        return false;
    }

    private Decision Emit(ActionKind kind, ScreenPoint? p = null) { actions++; return new(kind,p); }
    private Decision Finish() { yielded=true; return new(ActionKind.Return); }
}
