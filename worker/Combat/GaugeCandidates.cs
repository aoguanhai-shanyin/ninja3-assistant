using System.Buffers.Binary;
using System.Numerics;
using System.Runtime.Intrinsics;
using OpenCvSharp;

namespace Ninja3Worker;

// A button can fire only if its gauge has at least 28 lit rays, or one of
// the follow-up feathers has at least 39% cyan pixels. Check these necessary
// conditions for every possible template position before matching artwork.
internal sealed class GaugeCandidates
{
    // Zero padding represents offscreen pixels at the left edge and permits
    // unaligned 64-bit reads at the right edge. No source row is read past its end.
    private const int Left = sizeof(ulong), Columns = 192, Rows = 480, Pitch = Columns / 8 + 2 * Left;
    private readonly byte[] lit = new byte[Pitch * Rows];
    private readonly Rect upper, lower, prompt, feathers;
    private readonly Point[] arc;

    internal GaugeCandidates(Point[] arc, Rect upperArea, Mat compact, Rect lowerArea, Mat skill,
        Rect handArea, Mat? hand, Rect chainArea, Mat chain, Point[] offsets)
    {
        this.arc = arc;
        upper = Centers(upperArea, compact); // The smaller upper icon covers both scales.
        lower = Centers(lowerArea, skill);
        if (hand is not null)
            prompt = new(handArea.X - 6, handArea.Y - 48,
                handArea.Width - hand.Width + 1, handArea.Height - hand.Height + 1);
        var origin = Centers(chainArea, chain);
        int left = offsets.Min(p => p.X), top = offsets.Min(p => p.Y);
        feathers = new(origin.X + left - 5, origin.Y + top - 5,
            origin.Width + offsets.Max(p => p.X) - left + 10, origin.Height + offsets.Max(p => p.Y) - top + 10);

        static Rect Centers(Rect area, Mat icon) => new(area.X + icon.Width / 2, area.Y + icon.Height / 2,
            area.Width - icon.Width + 1, area.Height - icon.Height + 1);
    }

    internal unsafe bool MayHaveButton(Mat rgba)
    {
        if (!Vector256.IsHardwareAccelerated || !BitConverter.IsLittleEndian || rgba.Type() != MatType.CV_8UC4 ||
            feathers.Left < 0 || feathers.Top < 0 || rgba.Width < Math.Max(Columns, feathers.Right + 7) ||
            rgba.Height < Math.Max(Rows, feathers.Bottom))
            return true;
        byte* data = (byte*)rgba.Data;
        long stride = rgba.Step();
        int blue = 0;
        for (int y = feathers.Y; y < feathers.Bottom; y++)
        {
            int* row = (int*)(data + y * stride);
            for (int x = feathers.X; x < feathers.Right; x += 8)
            {
                var color = Vector256.Load(row + x);
                var red = color & Vector256.Create(255);
                var green = (color >>> 8) & Vector256.Create(255);
                var cyan = (color >>> 16) & Vector256.Create(255);
                var hit = Vector256.GreaterThan(cyan, Vector256.Create(180)) &
                    Vector256.GreaterThan(green, Vector256.Create(135)) &
                    Vector256.GreaterThan(cyan - red, Vector256.Create(30)) &
                    Vector256.GreaterThan(green - red, Vector256.Create(9));
                blue += BitOperations.PopCount(hit.ExtractMostSignificantBits());
            }
            if (blue >= 11 * 11 * .39)
            {
                GC.KeepAlive(rgba);
                return true;
            }
        }
        // Only current-frame samples. White or gold may contribute a ray.
        for (int y = 0; y < Rows; y++)
        {
            int* row = (int*)(data + y * stride);
            for (int x = 0; x < Columns; x += 8)
            {
                var color = Vector256.Load(row + x);
                var red = color & Vector256.Create(255);
                var green = (color >>> 8) & Vector256.Create(255);
                var cyan = (color >>> 16) & Vector256.Create(255);
                var gold = Vector256.GreaterThan(red, Vector256.Create(154)) &
                    Vector256.GreaterThan(green, Vector256.Create(94)) &
                    Vector256.GreaterThan(red - green, Vector256.Create(7)) &
                    Vector256.GreaterThan(green - cyan, Vector256.Create(61));
                var white = Vector256.GreaterThan(Vector256.Min(red, Vector256.Min(green, cyan)), Vector256.Create(194));
                lit[y * Pitch + Left + x / 8] = (byte)(gold | white).ExtractMostSignificantBits();
            }
        }
        GC.KeepAlive(rgba);
        return Possible(upper, 48) || Possible(lower, 54) ||
            prompt.Width > 0 && (Possible(prompt, 58) || Possible(prompt, 63));
    }

    // Shift the ring samples together for up to 56 candidate centers per word.
    // A fifth missing ray rules out a full charge even with white enabled.
    private bool Possible(Rect centers, int radius)
    {
        if (centers.Left - radius - 5 < -8 * Left || centers.Right + radius + 5 > Columns ||
            centers.Bottom + radius + 5 > Rows) return true;
        for (int x = centers.X; x < centers.Right; x += 56)
        for (int y = centers.Y; y < centers.Bottom; y++)
        {
            ulong none = (1UL << Math.Min(56, centers.Right - x)) - 1;
            ulong one = none, two = none, three = none, four = none;
            foreach (var ray in arc)
            {
                ulong hits = 0;
                for (int r = radius - 5; r <= radius + 5; r += 2)
                {
                    int row = y + ray.Y * r / 100;
                    if (row < 0) continue;
                    int col = x + ray.X * r / 100 + 8 * Left;
                    hits |= BinaryPrimitives.ReadUInt64LittleEndian(lit.AsSpan(row * Pitch + col / 8)) >> (col % 8);
                }
                four = (four & hits) | three;
                if (four == 0) break;
                three = (three & hits) | two;
                two = (two & hits) | one;
                one = (one & hits) | none;
                none &= hits;
            }
            if (four != 0) return true;
        }
        return false;
    }
}
