using System.Numerics;
using OpenCvSharp;

namespace Ninja3Worker;

// The family abyss list has a fixed refresh control and a horizontal strip of team cards.
internal static class FamilyAbyssTeamList
{
    internal readonly record struct Team(ulong Avatar, ulong ListingId, ScreenPoint? Join);
    internal sealed record View(Team[] Teams, bool CanScrollLeft, bool CanScrollRight, ulong Signature, bool NoAttempts);

    public static unsafe View? Read(Mat rgba)
    {
        if (!ListLayout(rgba, dimmed: false)) return null;
        List<Team> teams = [];
        const int leftEdge = 205;
        bool clippedLeft = false, clippedRight = false;
        ulong signature = 0;
        var band = new ReadOnlySpan<Vec4b>((void*)rgba.Ptr(715), rgba.Cols);
        for (int x = leftEdge; x < band.Length;)
        {
            if (!CardBand(band[x])) { x++; continue; }
            int left = x++;
            while (x < band.Length && CardBand(band[x])) x++;
            int width = x - left;
            if (width < 2) continue;
            // Include clipped edges; moving the strip can expose a previously hidden card.
            signature = (signature ^ (uint)(left << 12 | width)) * 1099511628211UL;
            clippedLeft |= left <= leftEdge + 2 && width < 386;
            clippedRight |= x >= band.Length - 4;
            if (width is < 386 or > 396) continue;
            var avatar = Fingerprint(rgba, new Rect(left + 11, 624, 79, 79));
            int plus = x - 47;
            bool join = Plus(rgba, plus) && !FullCount(rgba, left);
            // Equal avatars are common. The name artwork and availability distinguish those pages
            // without reading text or reacting to an 8/10 to 9/10 count change.
            var name = Fingerprint(rgba, new Rect(left + 103, 624, 180, 33));
            ulong listingId = (avatar * 1099511628211UL) ^ name;
            signature = ((signature ^ listingId) * 1099511628211UL) ^ (join ? 1UL : 0UL);
            teams.Add(new(avatar, listingId, join ? new(plus, 665) : null));
        }
        return new(teams.ToArray(), clippedLeft, clippedRight, signature, ZeroAttempts(rgba));
    }

    internal static ScreenPoint? DismissNotice(Mat rgba)
    {
        if (!ListLayout(rgba, dimmed: true) ||
            !White(rgba.At<Vec4b>(250, 320)) || !White(rgba.At<Vec4b>(466, 960)) ||
            !Yellow(rgba.At<Vec4b>(515, 550)) || !Yellow(rgba.At<Vec4b>(515, 725)) ||
            Yellow(rgba.At<Vec4b>(510, 885)) || Yellow(rgba.At<Vec4b>(510, 400))) return null;
        return new(640, 527);
    }

    internal static ulong RoomLeaderAvatar(Mat rgba) => Fingerprint(rgba, new Rect(20, 152, 38, 38));
    internal static bool SameAvatar(ulong first, ulong second) => BitOperations.PopCount(first ^ second) <= 10;

    private static bool ListLayout(Mat rgba, bool dimmed)
    {
        if (rgba.Type() != MatType.CV_8UC4 || rgba.Size() != new Size(1280, 720)) return false;
        // Refresh's curved white arrows, plus the two ends of the purple boss-panel border.
        int brightness = rgba.At<Vec4b>(640, 142).Item0;
        if (dimmed ? brightness is < 35 or > 150 : brightness < 225) return false;
        if (Math.Abs(rgba.At<Vec4b>(654, 150).Item0 - brightness) > 18 ||
            Math.Abs(rgba.At<Vec4b>(651, 159).Item0 - brightness) > 18) return false;
        foreach (int x in new[] { 530, 1100 })
        {
            var p = rgba.At<Vec4b>(138, x);
            if (Math.Abs(p.Item0 - 167 * brightness / 255) > 12 ||
                Math.Abs(p.Item1 - 127 * brightness / 255) > 12 ||
                Math.Abs(p.Item2 - 215 * brightness / 255) > 12) return false;
        }
        return true;
    }

    private static bool CardBand(Vec4b p) => Math.Abs(p.Item0 - 179) <= 9 &&
        Math.Abs(p.Item1 - 145) <= 9 && Math.Abs(p.Item2 - 215) <= 9;
    private static bool White(Vec4b p) => p.Item0 >= 232 && p.Item1 >= 232 && p.Item2 >= 232;
    private static bool Yellow(Vec4b p) => p.Item0 > 210 && p.Item1 > 145 && p.Item1 - p.Item2 > 72;

    private static bool Plus(Mat rgba, int x)
    {
        bool Ink(int dx, int dy) => White(rgba.At<Vec4b>(665 + dy, x + dx));
        return Ink(0, 0) && Ink(-12, 0) && Ink(12, 0) && Ink(0, -12) && Ink(0, 12) &&
            !Ink(-12, -12) && !Ink(12, 12);
    }

    private static bool FullCount(Mat rgba, int left)
    {
        // 10/10 has five separate strokes across the numeric band. A grey/missing plus is rejected separately.
        Span<bool> columns = stackalloc bool[125];
        columns.Clear();
        var pixels = rgba.AsRows<Vec4b>();
        for (int y = 669; y <= 693; y++)
        {
            var row = pixels[y].Slice(left + 162, columns.Length);
            for (int x = 0; x < columns.Length; x++) columns[x] |= White(row[x]);
        }
        int runs = 0;
        bool previous = false;
        foreach (bool ink in columns)
        {
            if (ink && !previous) runs++;
            previous = ink;
        }
        return runs == 5;
    }

    private static bool ZeroAttempts(Mat rgba)
    {
        using var digit = rgba.SubMat(new Rect(819, 504, 38, 29));
        using var ink = new Mat();
        Cv2.InRange(digit, new Scalar(218, 218, 218, 0), Scalar.All(255), ink);
        var r = Cv2.BoundingRect(ink);
        if (r.Height is < 15 or > 20 || r.Width is < 9 or > 15) return false;
        int mid = r.X + r.Width / 2;
        bool On(int dx, int y) => ink.At<byte>(r.Y + y, dx) != 0;
        return On(mid, 1) && On(mid, r.Height - 2) &&
            On(r.X + 1, r.Height / 2) && On(r.Right - 2, r.Height / 2) &&
            !On(mid, r.Height / 4) && !On(mid, r.Height / 2) && !On(mid, 3 * r.Height / 4);
    }

    private static ulong Fingerprint(Mat rgba, Rect box)
    {
        using var portrait = rgba.SubMat(box);
        using var gray = portrait.CvtColor(ColorConversionCodes.RGBA2GRAY);
        using var small = gray.Resize(new Size(9, 8), interpolation: InterpolationFlags.Area);
        ulong hash = 0;
        var rows = small.AsRows<byte>();
        for (int y = 0; y < 8; y++)
        {
            var row = rows[y];
            for (int x = 1; x <= 8; x++)
                hash = (hash << 1) | (row[x] > row[x - 1] ? 1UL : 0UL);
        }
        return hash;
    }
}
