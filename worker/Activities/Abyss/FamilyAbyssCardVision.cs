using System.Numerics;
using OpenCvSharp;

namespace Ninja3Worker;

// Coordinates are in upright 1280x720 BGRA frames from the Worker.
internal sealed class FamilyAbyssCardVision : IDisposable
{
    internal enum PageKind { Unknown, Panel, Detail, SelectSlot }
    internal enum DetailAction { None, Equip, Remove }
    internal enum Grade { Empty, White, Purple, Yellow }
    internal enum Kind { Ordinary, Percent, Wind, Shield }
    internal readonly record struct Card(int X, Grade Quality, Kind Special, ulong Fingerprint)
    {
        public bool SameArt(Card other) => Quality == other.Quality &&
            BitOperations.PopCount(Fingerprint ^ other.Fingerprint) <= 11;
    }
    internal sealed record View(PageKind Page, Card[] Slots, Card[] Inventory,
        DetailAction Action = DetailAction.None, DetailAction Auto = DetailAction.None);

    private static readonly View Unknown = new(PageKind.Unknown, [], []);
    private static readonly int[] Centers = [120, 329, 537, 745, 954, 1162];
    private const int IconWidth = 16, IconHeight = 12, SearchWidth = 18, SearchHeight = 14;
    private const double IconThreshold = .88;
    private readonly List<Icon> icons = [];
    private readonly Dictionary<string, Mat> buttons = [];
    private readonly Mat gray = new(), iconSearch = new(), small = new(), scores = new();
    private readonly PixelCache<(Kind Special, ulong Hash)> artworkCache = new(12);
    private readonly PixelCache<DetailAction> autoCache = new(2), detailCache = new(2);

    // Keep complete grayscale crops for one panel and the two possible button
    // labels. A moving card can reuse its artwork but never its position or grade.
    private sealed class PixelCache<T>(int capacity) where T : struct
    {
        private readonly (byte[] Pixels, T Result)[] entries = new (byte[], T)[capacity];
        private int next;

        public bool TryGet(ReadOnlySpan<byte> pixels, out T value)
        {
            foreach (var entry in entries)
                if (pixels.SequenceEqual(entry.Pixels))
                {
                    value = entry.Result;
                    return true;
                }
            value = default;
            return false;
        }

        public void Add(ReadOnlySpan<byte> pixels, T value)
        {
            ref var entry = ref entries[next];
            entry.Pixels ??= new byte[pixels.Length];
            pixels.CopyTo(entry.Pixels);
            entry.Result = value;
            next = (next + 1) % entries.Length;
        }
    }

    public FamilyAbyssCardVision(string assets)
    {
        var folder = Path.Combine(assets, "abyss", "cards");
        if (!Directory.Exists(folder)) return;
        foreach (var file in Directory.EnumerateFiles(folder, "*.png"))
        {
            string name = Path.GetFileNameWithoutExtension(file);
            if (name is "detail-equip" or "detail-remove" or "auto-equip" or "auto-remove" or "room-cards" or "collapse-deployment")
                buttons.Add(name, Cv2.ImRead(file, ImreadModes.Grayscale));
            else if (Enum.TryParse<Kind>(name.Split('-')[0], true, out var kind) && kind != Kind.Ordinary)
            {
                using var icon = Cv2.ImRead(file, ImreadModes.Grayscale);
                if (icon.Size() == new Size(64, 64))
                {
                    // Purple group variants can cover the upper right of the icon with a 群 badge.
                    using var artwork = new Mat(icon, new Rect(0, 16, 64, 48));
                    icons.Add(new(kind, artwork.Resize(new Size(IconWidth, IconHeight), interpolation: InterpolationFlags.Area)));
                }
            }
        }
    }

    internal ScreenPoint? RoomCardButton(Mat bgra) =>
        FindRoomButton(bgra, "room-cards", new(830, 609, 140, 96), new(67, 44), new(33, 42));

    internal ScreenPoint? CollapseDeploymentButton(Mat bgra) =>
        FindRoomButton(bgra, "collapse-deployment", new(977, 622, 67, 75), new(30, 44), new(15, 22));

    private ScreenPoint? FindRoomButton(Mat bgra, string name, Rect area, Size size, Point tapOffset)
    {
        if (!buttons.TryGetValue(name, out var template) || template.Size() != size)
            return null;
        using var search = new Mat(bgra, area);
        Cv2.CvtColor(search, gray, ColorConversionCodes.BGRA2GRAY);
        // Squared difference rejects controls dimmed behind the leave-team dialog.
        Cv2.MatchTemplate(gray, template, scores, TemplateMatchModes.SqDiffNormed);
        Cv2.MinMaxLoc(scores, out double error, out _, out var pos, out _);
        return error < .05 ? new(area.X + pos.X + tapOffset.X, area.Y + pos.Y + tapOffset.Y) : null;
    }

    public void RequireTemplates()
    {
        foreach (var kind in new[] { Kind.Percent, Kind.Wind, Kind.Shield })
            if (!icons.Any(icon => icon.Kind == kind))
                throw new InvalidDataException($"深渊卡图标缺失或尺寸错误：abyss/cards/{kind.ToString().ToLowerInvariant()}-*.png (64×64)");
        foreach (var name in new[] { "detail-equip", "detail-remove", "auto-equip", "auto-remove" })
        {
            var size = name.StartsWith("detail", StringComparison.Ordinal) ? new Size(80, 42) : new Size(117, 40);
            if (!buttons.TryGetValue(name, out var value) || value.Size() != size)
                throw new InvalidDataException($"深渊卡按钮模板缺失或尺寸错误：abyss/cards/{name}.png ({size.Width}×{size.Height})");
        }
    }

    public unsafe View Read(Mat bgra)
    {
        if (bgra.Size() != new Size(1280, 720) || bgra.Type() != MatType.CV_8UC4) return Unknown;
        // The dimmed stock strip is still visible on either side of a detail dialog.
        if (Near(bgra.At<Vec4b>(444, 200), 34, 22, 26) && Near(bgra.At<Vec4b>(444, 1100), 34, 22, 26) &&
            Near(bgra.At<Vec4b>(148, 1000), 23, 20, 15) && YellowButton(bgra.At<Vec4b>(570, 828)))
            return new(PageKind.Detail, [], [], Button(bgra, "detail", new(882, 550, 80, 42)));

        if (!Near(bgra.At<Vec4b>(444, 200), 131, 86, 103) || !Near(bgra.At<Vec4b>(444, 1100), 131, 86, 103) ||
            !YellowButton(bgra.At<Vec4b>(370, 1090)) || bgra.At<Vec4b>(45, 1222).Item0 < 225) return Unknown;

        List<Card> inventory = [];
        // The untitled band under the artwork spans ~177 px even after a horizontal scroll.
        // Ignore clipped edge cards until the next swipe exposes their whole artwork.
        var band = new ReadOnlySpan<Vec4b>((void*)bgra.Ptr(640), bgra.Cols);
        for (int left = 0; left < band.Length;)
        {
            Grade quality = Color(band[left]);
            int right = left + 1;
            while (right < band.Length && Color(band[right]) == quality) right++;
            if (quality != Grade.Empty && left > 0 && right < band.Length && right - left is >= 167 and <= 187)
                inventory.Add(ReadCard(bgra, (left + right - 1) / 2, 563, quality));
            left = right;
        }
        bool selecting = inventory.Count == 1 && Math.Abs(inventory[0].X - 640) <= 3 &&
            !HasQuantityBadge(bgra, inventory[0].X);
        // The selected card floats alone below six shaking slots. Read those slots again after placement.
        if (selecting) return new(PageKind.SelectSlot, [], inventory.ToArray());

        var slots = new Card[Centers.Length];
        for (int i = 0; i < slots.Length; i++)
        {
            int x = Centers[i];
            var left = bgra.At<Vec4b>(278, x - 45);
            var right = bgra.At<Vec4b>(278, x + 45);
            Grade grade = Color(left);
            if (grade != Color(right) || grade == Grade.Empty && !(Near(left, 0, 0, 0) && Near(right, 0, 0, 0)))
                return Unknown;
            slots[i] = grade == Grade.Empty ? new(x, grade, Kind.Ordinary, 0) : ReadCard(bgra, x, 205, grade);
        }
        return new(PageKind.Panel, slots, inventory.ToArray(), Auto: Button(bgra, "auto", new(1090, 351, 117, 40)));
    }

    private Card ReadCard(Mat image, int x, int y, Grade grade)
    {
        using var search = new Mat(image, new Rect(x - 36, y - 36, 72, 72));
        Cv2.CvtColor(search, gray, ColorConversionCodes.BGRA2GRAY);
        var crop = gray.AsSpan<byte>();
        if (artworkCache.TryGet(crop, out var known))
            return new(x, grade, known.Special, known.Hash);
        using var artwork = new Mat(gray, new Rect(0, 16, 72, 56));
        Cv2.Resize(artwork, iconSearch, new Size(SearchWidth, SearchHeight), interpolation: InterpolationFlags.Area);
        Kind special = Kind.Ordinary;
        double best = IconThreshold;
        var pixels = iconSearch.AsSpan<byte>();
        Span<float> searchValues = stackalloc float[SearchWidth * SearchHeight];
        for (int i = 0; i < pixels.Length; i++) searchValues[i] = pixels[i];
        foreach (var icon in icons)
        {
            if (!icon.MayMatch(searchValues)) continue;
            double score = Match(iconSearch, icon.Image);
            if (score > best) { best = score; special = icon.Kind; }
        }
        using var center = new Mat(gray, new Rect(4, 4, 64, 64));
        Cv2.Resize(center, small, new Size(8, 8), interpolation: InterpolationFlags.Area);
        double mean = Cv2.Mean(small).Val0;
        ulong hash = 0;
        foreach (byte pixel in small.AsSpan<byte>())
            hash = (hash << 1) | (pixel >= mean ? 1UL : 0UL);
        artworkCache.Add(crop, (special, hash));
        return new(x, grade, special, hash);
    }

    // Each 18x14 strip has just nine possible alignments with a 16x12 icon.
    // Reject clear negatives by normalized correlation before paying for a
    // full OpenCV match. Keep OpenCV's original threshold and tie-breaking
    // for potential hits, including all low-contrast and ambiguous patches.
    private sealed class Icon(Kind kind, Mat image)
    {
        public Kind Kind => kind;
        public Mat Image => image;
        private const int Count = IconWidth * IconHeight;
        private readonly float[] pixels = Array.ConvertAll(image.AsSpan<byte>().ToArray(), b => (float)b);
        private readonly double mean = Cv2.Mean(image).Val0;
        private readonly double squares = Cv2.Norm(image, NormTypes.L2SQR);

        public bool MayMatch(ReadOnlySpan<float> search)
        {
            const double minEnergy = Count * 4; // Fall back below two gray levels of standard deviation.
            const double minimum = IconThreshold - .08; // Allow for OpenCV's floating-point roundoff.
            double iconEnergy = squares - Count * mean * mean;
            if (iconEnergy < minEnergy || IconWidth % Vector<float>.Count != 0) return true;
            for (int top = 0; top <= SearchHeight - IconHeight; top++)
            for (int left = 0; left <= SearchWidth - IconWidth; left++)
            {
                // Even 192 * 255² fits exactly in a single-precision significand.
                Vector<float> dot = default, sum = default, square = default;
                for (int row = 0; row < IconHeight; row++)
                {
                    var patch = search.Slice((top + row) * SearchWidth + left, IconWidth);
                    for (int x = 0; x < IconWidth; x += Vector<float>.Count)
                    {
                        var p = new Vector<float>(patch[x..]);
                        dot += p * new Vector<float>(pixels, row * IconWidth + x);
                        sum += p;
                        square += p * p;
                    }
                }
                double total = Vector.Sum(sum);
                double energy = Vector.Sum(square) - total * total / Count;
                if (energy < minEnergy || Vector.Sum(dot) - total * mean >= minimum * Math.Sqrt(energy * iconEnergy))
                    return true;
            }
            return false;
        }
    }

    private DetailAction Button(Mat bgra, string prefix, Rect glyph)
    {
        using var search = new Mat(bgra, new Rect(glyph.X - 2, glyph.Y - 2, glyph.Width + 4, glyph.Height + 4));
        Cv2.CvtColor(search, gray, ColorConversionCodes.BGRA2GRAY);
        var cache = prefix == "auto" ? autoCache : detailCache;
        var pixels = gray.AsSpan<byte>();
        if (cache.TryGet(pixels, out var action)) return action;
        if (buttons.TryGetValue(prefix + "-equip", out var equip) && equip.Size() == glyph.Size && Match(gray, equip) > .90)
            action = DetailAction.Equip;
        else if (buttons.TryGetValue(prefix + "-remove", out var remove) && remove.Size() == glyph.Size && Match(gray, remove) > .90)
            action = DetailAction.Remove;
        cache.Add(pixels, action);
        return action;
    }

    private double Match(Mat image, Mat template)
    {
        Cv2.MatchTemplate(image, template, scores, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(scores, out _, out double best);
        return best;
    }

    private static bool HasQuantityBadge(Mat image, int x)
    {
        // Inventory stacks carry a dark-outlined ×N badge. The selected card does not.
        int dark = 0;
        for (int y = 470; y <= 500; y += 3)
            for (int dx = 48; dx <= 84; dx += 3)
            {
                var p = image.At<Vec4b>(y, x + dx);
                if (Math.Max(p.Item0, Math.Max(p.Item1, p.Item2)) < 135) dark++;
            }
        return dark >= 7;
    }

    private static Grade Color(Vec4b p)
    {
        int b = p.Item0, g = p.Item1, r = p.Item2;
        if (r > 215 && r - b > 60 && g > 145) return Grade.Yellow;
        if (b > 140 && b - g > 32 && r - g > 12) return Grade.Purple;
        if (b >= 145 && b - g is >= 0 and < 38 && g - r is >= -6 and < 45) return Grade.White;
        return Grade.Empty;
    }

    private static bool Near(Vec4b p, int b, int g, int r) =>
        Math.Abs(p.Item0 - b) <= 12 && Math.Abs(p.Item1 - g) <= 12 && Math.Abs(p.Item2 - r) <= 12;
    private static bool YellowButton(Vec4b p) => p.Item2 > 205 && p.Item1 > 150 && p.Item1 - p.Item0 > 85;

    public void Dispose()
    {
        foreach (var icon in icons) icon.Image.Dispose();
        foreach (var button in buttons.Values) button.Dispose();
        gray.Dispose();
        iconSearch.Dispose();
        small.Dispose();
        scores.Dispose();
    }
}
