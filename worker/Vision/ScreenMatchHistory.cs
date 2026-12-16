using OpenCvSharp;

namespace Ninja3Worker;

// Bounded to one reader. Store only observations that needed a full search.
// Never retain a frame stamp, a proposed action or a borrowed Mat.
internal sealed class ScreenMatchHistory
{
    private const int Capacity = 2 * 1024 * 1024;
    private readonly Dictionary<Key, (int Offset, ScreenPoint? Point)> observations = [];
    private byte[] pixels = [];
    private int used;

    internal void Clear()
    {
        observations.Clear();
        pixels = [];
        used = 0;
    }

    internal readonly record struct Key(ScreenTemplate Template, Rect Area, double Minimum, bool Dimmed, int Sample)
    {
        internal static Key? For(Mat gray, ScreenTemplate template, Rect area, double minimum, bool dimmed)
        {
            if (area.Width * (long)area.Height is < 2400 or > 128 * 1024) return null;
            // A short sample picks a candidate only. Collisions go through TryRead.
            var rows = gray.AsRows<byte>();
            int x = area.X + area.Width / 2, y = area.Y + area.Height / 2;
            int sample = rows[area.Y][x] | rows[y][area.X] << 8 | rows[y][x] << 16 | rows[y][area.Right - 1] << 24;
            return new(template, area, minimum, dimmed, sample);
        }
    }

    internal bool TryRead(Mat gray, Key? query, out ScreenPoint? result)
    {
        result = null;
        if (query is not { } key || !observations.TryGetValue(key, out var previous)) return false;
        var rows = gray.AsRows<byte>();
        var area = key.Area;
        int offset = previous.Offset;
        for (int y = area.Top; y < area.Bottom; y++, offset += area.Width)
            if (!rows[y].Slice(area.X, area.Width).SequenceEqual(pixels.AsSpan(offset, area.Width))) return false;
        result = previous.Point;
        return true;
    }

    internal void Remember(Mat gray, Key? query, ScreenPoint? result)
    {
        if (query is not { } key) return;
        var area = key.Area;
        int bytes = area.Width * area.Height;
        int offset;
        if (observations.TryGetValue(key, out var prior))
            offset = prior.Offset;
        else
        {
            if (used + bytes > Capacity)
            {
                observations.Clear();
                used = 0;
            }
            if (pixels.Length < used + bytes)
                Array.Resize(ref pixels, Math.Max(used + bytes, Math.Min(Capacity, pixels.Length * 2)));
            offset = used;
            used += bytes;
        }
        observations[key] = (offset, result);
        var rows = gray.AsRows<byte>();
        for (int y = area.Top; y < area.Bottom; y++, offset += area.Width)
            rows[y].Slice(area.X, area.Width).CopyTo(pixels.AsSpan(offset, area.Width));
    }
}
