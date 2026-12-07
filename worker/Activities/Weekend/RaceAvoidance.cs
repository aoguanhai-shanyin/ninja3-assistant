using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RaceAvoidance(bool brawl = false, string? spikeImage = null) : IDisposable
{
    private const int Columns = FrameLoop.Width / 4;
    private const int GroundRows = 140;
    private const int BrawlGroundRows = 178;
    private const int FirstGroundY = 300;
    private const int SampleTop = FirstGroundY - 20;
    private const int SampleBottom = FirstGroundY + 2 * (BrawlGroundRows - 1) + 40;
    private const int DeepReefBottom = 650;
    private readonly int[] sum = new int[(SampleBottom - SampleTop + 1) * Columns];
    private readonly float[] contrast = new float[BrawlGroundRows * Columns];
    private readonly Mat ownedGray = new();
    private readonly Mat orange = new();
    private readonly Mat labels = new();
    private readonly Mat stats = new();
    private readonly Mat center = new();
    private readonly Mat contours = new();
    private readonly Mat spikeScores = new();
    private readonly Mat seaHsv = new();
    private readonly Mat seaBgr = new();
    private readonly (Mat Image, int OffsetX, int BaseY)[] spikeTemplates = LoadSpikes(spikeImage);
    private readonly float[] scratch = new float[Columns];
    private readonly int[] wallSums = new int[FrameLoop.Width + 1];
    private int playerX = brawl ? 475 : 600, playerY = 350;
    private int? ground;
    private string? prior;
    private long lastJump;
    private (string Kind, int Distance, long Time)? previous;
    private (int Distance, long Time)? priorPit;
    private double speed;
    private bool brawlHazardObserved;
    private long brawlHazardUntil;
    public string? LastDodge { get; private set; }
    public bool BrawlHazardAhead { get; private set; }

    internal ScreenPoint ReadPlayer(Mat frame)
    {
        TrackPlayer(frame);
        return new(playerX, playerY);
    }

    public ScreenPoint? Dodge(Mat frame, WeekendPeak[] peaks, long at, Mat? uprightGray = null)
    {
        LastDodge = null;
        bool brawlHazard = false;
        bool deepReef = false, fastApproach = false;
        int? pitDistance = null;
        if (uprightGray is null) Cv2.CvtColor(frame, ownedGray, ColorConversionCodes.RGBA2GRAY);
        Mat gray = uprightGray ?? ownedGray;
        TrackPlayer(frame);
        int before = Math.Max(38, (playerX - 240) / 4), end = Math.Max(before + 12, (playerX - 70) / 4);
        int groundRows = brawl ? BrawlGroundRows : GroundRows;
        float best = -1, close = -1;
        int row = 0, closeRow = 0;
        MakeContrast(gray, before, end, 0, groundRows);
        for (int i = 0; i < groundRows; i++)
        {
            int y = FirstGroundY + 2 * i - 15;
            if (y < playerY + 45)
                continue;
            float value = Median(i, before, end);
            if (value > best)
            {
                best = value;
                row = i;
            }
            if (ground is { } previousHeight && Math.Abs(y - previousHeight) <= 90 && value > close)
            {
                close = value;
                closeRow = i;
            }
        }
        int floor = ground ?? 540;
        if (best > 15)
        {
            int candidate = 285 + row * 2;
            floor = ground is null || Math.Abs(candidate - floor) <= 90 ? candidate :
                close > Math.Max(12, best * .5) ? 285 + closeRow * 2 : floor;
        }
        ground = floor;
        string? hazard = null;
        bool duck = false;
        bool dropFace = false;
        if (best > 15)
        {
            int missing = 0, start = Math.Min(brawl ? 980 : 1000, playerX + (brawl ? 60 : 100));
            int span = brawl ? 300 : 240;
            float ledge = Math.Max(15, best * .25f);
            int firstRow = Math.Max(0, row - 35), lastRow = Math.Min(groundRows, row + 36);
            MakeContrast(gray, start / 4, (start + span) / 4, firstRow, lastRow);
            for (int x = start; x <= start + span - 30; x += 30)
            {
                bool supported = false;
                for (int i = firstRow; i < lastRow; i++)
                    if (Median(i, x / 4, (x + 30) / 4) >= ledge)
                    {
                        supported = true;
                        break;
                    }
                missing = supported ? 0 : missing + 1;
                if (missing >= 2)
                {
                    brawlHazard = brawl;
                    if (brawl) pitDistance = x - 30 - playerX;
                    else hazard = "pit";
                    break;
                }
            }
            // A tall dark wall hides the ledge behind it.
            if (Wall(gray, floor, start))
                hazard = "wall";
            if (brawl && hazard != "pit" && FindSpike(gray, floor, playerX) is { } spike)
            {
                brawlHazard = true;
                if (spike.X - playerX <= 210) hazard = "spike";
            }
        }
        if (brawl && FindForwardDrop(gray, playerX) is { } drop)
        {
            dropFace = brawlHazard = true;
            pitDistance = drop - playerX;
        }
        if (pitDistance is { } pitRange)
        {
            double approach = 0;
            if (priorPit is { } prev && at > prev.Time && at - prev.Time <= Qpc.Milliseconds(300))
            {
                double observed = (prev.Distance - pitRange) / System.Diagnostics.Stopwatch.GetElapsedTime(prev.Time, at).TotalSeconds;
                if (observed is > 0 and < 2350) approach = observed;
            }
            int jumpLead = Math.Clamp(90 + (int)(approach * .28), 210, 350);
            if (pitRange <= jumpLead && (dropFace || hazard != "wall"))
            {
                hazard = "pit";
                fastApproach = approach >= 550;
            }
        }
        priorPit = pitDistance is { } latestPit ? (latestPit, at) : null;
        if (brawl && FindSeaSpike(frame, playerX) is { } coral)
        {
            brawlHazard = true;
            deepReef = coral.Y >= DeepReefBottom;
            if (coral.X - playerX <= (deepReef ? 300 : 210)) hazard = "spike";
        }
        // Keep down-flip disabled when a confirmed hazard disappears for a few frames.
        // Only current observations below can request a jump.
        if (deepReef || dropFace || pitDistance is <= 280 || brawlHazard && brawlHazardObserved)
            brawlHazardUntil = at + Qpc.Milliseconds(350);
        BrawlHazardAhead = at < brawlHazardUntil;
        brawlHazardObserved = brawlHazard;
        var obstacles = peaks.Where(peak => peak.Kind is "spike" or "spike-needle" or "gate" or "plant" or "bomb")
            .Where(peak => peak.Bounds.Right > playerX + 15 &&
                (peak.Kind == "bomb" ? peak.Bounds.Bottom > floor - 170 : Math.Abs(peak.Bounds.Bottom - floor) < 130))
            .OrderBy(peak => peak.Bounds.X);
        if (obstacles.FirstOrDefault() is { Bounds.Width: > 0 } obstacle)
        {
            int distance = obstacle.Bounds.X - playerX;
            if (previous is { } observed && observed.Kind == obstacle.Kind)
            {
                double elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(observed.Time, at).TotalSeconds;
                if (elapsed is > 0 and < .25)
                {
                    double approach = (observed.Distance - distance) / elapsed;
                    if (approach is >= 0 and < 2500)
                        speed = (speed + approach) / 2;
                }
            }
            previous = (obstacle.Kind, distance, at);
            if (distance < Math.Clamp(speed * .28 + 60, 200, 360) && hazard != "pit")
            {
                hazard = obstacle.Kind;
                duck = hazard == "bomb";
            }
        }
        else
        {
            previous = null;
            speed = 0;
        }
        bool repeated = hazard == prior;
        prior = hazard;
        bool doubleJump = hazard == "pit" || brawl && hazard == "spike";
        if ((!repeated && !(fastApproach && hazard == "pit")) || hazard is null ||
            at - lastJump < Qpc.Milliseconds(doubleJump ? 320 : 550))
            return null;
        lastJump = at;
        LastDodge = hazard;
        return duck ? new(190, 630) : new(1090, 630);
    }

    private static unsafe int? FindForwardDrop(Mat gray, int runner)
    {
        // A downhill cliff can be farther below the runner than the floor search band.
        // A drop exposes the brighter background on the right of the dark rock down to the lower edge.
        for (int x = runner + 54; x <= Math.Min(1044, runner + 460); x += 4)
        {
            int hits = 0, bottom = 0;
            for (int y = 582; y < 712; y += 6)
            {
                byte* line = (byte*)gray.Ptr(y);
                int dark = 0, light = 0;
                for (int dx = 8; dx <= 28; dx += 4)
                {
                    dark += line[x - dx];
                    light += line[x + dx];
                }
                if (dark >= 6 * 82 || light - dark < 6 * 42) continue;
                hits++;
                if (y >= 690) bottom++;
            }
            if (hits >= 8 && bottom >= 3 && !ContinuousPlatform(x)) return x;
        }
        return null;

        bool ContinuousPlatform(int x)
        {
            // Vertical bridge supports are not cliffs if a deck crosses both sides above them.
            for (int y = 470; y <= 675; y += 3)
            {
                byte* top = (byte*)gray.Ptr(y - 10);
                byte* bottom = (byte*)gray.Ptr(y + 20);
                if (top[x - 50] - bottom[x - 50] >= 27 && top[x - 30] - bottom[x - 30] >= 27 &&
                    top[x + 20] - bottom[x + 20] >= 27 && top[x + 39] - bottom[x + 39] >= 27 &&
                    top[x + 57] - bottom[x + 57] >= 27)
                    return true;
            }
            return false;
        }
    }

    private static (Mat, int, int)[] LoadSpikes(string? path)
    {
        if (path is null || !File.Exists(path)) return [];
        using var source = Cv2.ImRead(path, ImreadModes.Grayscale);
        if (source.Empty()) return [];
        return new[] { (72, 125), (78, 155), (88, 175), (89, 225) }.Select(size =>
        {
            using var scaled = new Mat();
            Cv2.Resize(source, scaled, new Size(size.Item1, size.Item2));
            int x = size.Item1 * 24 / 100, y = size.Item2 * 44 / 100;
            using var crop = new Mat(scaled, new Rect(x, y, size.Item1 * 79 / 100 - x, size.Item2 * 94 / 100 - y));
            return (crop.Clone(), x, size.Item2 - y);
        }).ToArray();
    }

    internal ScreenPoint? FindSpike(Mat gray, int floor, int runnerX)
    {
        ScreenPoint? nearest = null;
        int left = runnerX + 12, right = Math.Min(1100, runnerX + 375);
        int top = Math.Max(150, floor - 160), bottom = Math.Min(625, floor + 30);
        foreach (var (template, offsetX, baseY) in spikeTemplates)
        {
            int y = Math.Max(top, floor - 23 - baseY);
            int end = Math.Min(bottom, floor + 33 - baseY + template.Height);
            if (right - left < template.Width || end - y < template.Height) continue;
            using var area = new Mat(gray, new Rect(left, y, right - left, end - y));
            Cv2.MatchTemplate(area, template, spikeScores, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(spikeScores, out _, out double similarity, out _, out Point location);
            int x = left + location.X - offsetX;
            if (similarity >= .83 && (nearest is null || x < nearest.Value.X))
                nearest = new(x, y + location.Y + baseY);
        }
        return nearest;
    }

    internal ScreenPoint? FindSeaSpike(Mat frame, int runnerX)
    {
        // Sea-floor coral spikes are pink and do not match the black rainforest spikes.
        int left = runnerX + 15;
        const int top = 285;
        var area = new Rect(left, top, Math.Min(1030 - left, 470), 660 - top);
        if (area.Width < 50 || WeekendVision.Share(frame, new(left, 215, area.Width, 95), Sea, step: 8) < .45)
            return null;
        using var crop = new Mat(frame, area);
        Cv2.CvtColor(crop, seaBgr, ColorConversionCodes.RGBA2BGR);
        Cv2.CvtColor(seaBgr, seaHsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(seaHsv, new Scalar(135, 70, 128), new Scalar(172, 255, 255), orange);
        int count = Cv2.ConnectedComponentsWithStats(orange, labels, stats, center);
        ScreenPoint? nearest = null;
        for (int i = 1; i < count; i++)
        {
            int x = left + stats.At<int>(i, 0), y = top + stats.At<int>(i, 1);
            int w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            if (nearest is { } other && x >= other.X) continue;
            int pixels = stats.At<int>(i, 4);
            bool shallow = x - left < 355 && w is >= 8 and <= 54 && h >= 68 && h >= w * 2.4 && pixels >= 300 &&
                y + h is >= 423 and < 596 &&
                WeekendVision.Share(frame, new(x - 10, y + h - 12, w + 30, 29), Sea, step: 5) >= .26;
            // Reefs below a cliff extend across the lower image edge instead of ending on the visible floor.
            bool deep = y is >= 415 and <= 540 && y + h >= DeepReefBottom && w is >= 20 and <= 105 &&
                h >= 120 && h >= w * 1.65 && pixels >= 1400;
            if (!shallow && !deep) continue;
            nearest = new(x, y + h);
        }
        return nearest;

        static bool Sea(Vec4b p) => p.Item2 >= 130 && p.Item1 - p.Item0 >= 29 && p.Item2 - p.Item0 >= 45;
    }

    private unsafe void MakeContrast(Mat gray, int from, int to, int firstRow, int lastRow)
    {
        int limit = FirstGroundY + 2 * (lastRow - 1) + 40;
        for (int y = SampleTop; y < limit; y++)
        {
            byte* line = (byte*)gray.Ptr(y);
            int a = (y - SampleTop) * Columns, b = a + Columns;
            for (int x = from; x < to; x++)
                sum[b + x] = sum[a + x] + line[4 * x];
        }
        for (int i = firstRow; i < lastRow; i++)
        {
            int y = FirstGroundY - SampleTop + 2 * i;
            for (int x = from; x < to; x++)
                contrast[i * Columns + x] = (sum[(y - 5) * Columns + x] - sum[(y - 20) * Columns + x]) / 15f -
                    (sum[(y + 40) * Columns + x] - sum[(y + 15) * Columns + x]) / 25f;
        }
    }

    private float Median(int row, int from, int to)
    {
        Span<float> slice = scratch.AsSpan(0, to - from);
        contrast.AsSpan(row * Columns + from, to - from).CopyTo(slice);
        slice.Sort();
        return (slice[(slice.Length - 1) / 2] + slice[slice.Length / 2]) / 2;
    }

    private unsafe void TrackPlayer(Mat frame)
    {
        Rect area = brawl ? new(220, 112, 580, 438) : new(220, 160, 580, 430);
        using var roi = new Mat(frame, area);
        Cv2.InRange(roi, new Scalar(150, brawl ? 95 : 40, 0, 0), new Scalar(255, brawl ? 255 : 240, 125, 255), orange);
        for (int y = 0; y < area.Height; y++)
        {
            Vec4b* pixels = (Vec4b*)roi.Ptr(y);
            byte* mask = (byte*)orange.Ptr(y);
            for (int x = 0; x < area.Width; x++)
            {
                if (mask[x] == 0) continue;
                Vec4b p = pixels[x];
                bool amber = p.Item0 * 20 > p.Item1 * 21 && p.Item1 > p.Item2;
                bool lime = brawl && p.Item1 >= p.Item0 && p.Item0 - p.Item2 >= 50 && p.Item1 - p.Item2 >= 65;
                if (!amber && !lime) mask[x] = 0;
            }
        }
        int count = Cv2.ConnectedComponentsWithStats(orange, labels, stats, center);
        double best = double.PositiveInfinity;
        ScreenPoint? found = null;
        for (int i = 1; i < count; i++)
        {
            int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1), w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            if (w < 6 || w > (brawl ? 56 : 30) || h < 2 || h > (brawl ? 10 : 5) ||
                w < h * 1.5 || y == 0 || y + h >= area.Height)
                continue;
            int dark = 0;
            foreach (int line in new[] { y - 1, y + h })
            {
                Vec4b* pixels = (Vec4b*)roi.Ptr(line);
                for (int col = x; col < x + w; col++)
                    if (WeekendVision.Maximum(pixels[col]) < 145)
                        dark++;
            }
            if (dark < w * 1.6)
                continue;
            var point = new ScreenPoint(x + area.X + (brawl ? 21 : 14), y + area.Y);
            if (brawl && Math.Abs(point.X - playerX) > 165) continue;
            double cost = Math.Abs(point.X - playerX) + Math.Abs(point.Y - playerY) * .3 - w * 2;
            if (cost < best)
            {
                best = cost;
                found = point;
            }
        }
        if (found is { } player)
            (playerX, playerY) = (player.X, player.Y);
    }

    private unsafe bool Wall(Mat gray, int floor, int ahead)
    {
        // The line is only useful next to a 24×70 dark face. Test that exact condition before Canny/Hough.
        const int faceWidth = 24, faceHeight = 70, darkLimit = faceWidth * faceHeight * 85;
        int left = playerX + 35, top = Math.Max(150, floor - 150);
        int right = Math.Min(FrameLoop.Width, ahead + 240);
        int lastFace = ahead + 179, faceTop = floor - 65;
        int sumLeft = brawl ? left - faceWidth : left;
        Array.Clear(wallSums, sumLeft, lastFace + faceWidth + 1 - sumLeft);
        for (int y = faceTop; y < faceTop + faceHeight; y++)
        {
            byte* line = (byte*)gray.Ptr(y);
            for (int x = sumLeft; x < lastFace + faceWidth; x++) wallSums[x + 1] += line[x];
        }
        bool anyDarkFace = false;
        for (int x = sumLeft; x < lastFace + faceWidth; x++)
        {
            wallSums[x + 1] += wallSums[x];
            if (x >= left + faceWidth - 1 && HasFace(x + 1 - faceWidth))
                anyDarkFace = true;
        }
        if (!anyDarkFace) return false;
        using var sample = new Mat(gray, new Rect(left, top, right - left, floor + 12 - top));
        Cv2.Canny(sample, contours, 70, 150);
        foreach (var line in Cv2.HoughLinesP(contours, 1, Math.PI / 180, 30, 30, 7))
        {
            int x = Math.Min(line.P1.X, line.P2.X), y = Math.Max(line.P1.Y, line.P2.Y);
            if (Math.Abs(line.P1.X - line.P2.X) >= 8 || x >= ahead - left + 180 ||
                y <= sample.Rows - 35 || (x < ahead - left && Math.Abs(line.P1.Y - line.P2.Y) < 60))
                continue;
            int candidate = left + x;
            if (HasFace(candidate))
                return true;
        }
        return false;

        bool HasFace(int x)
        {
            int face = wallSums[x + faceWidth] - wallSums[x];
            // A cliff can draw the same vertical line, but its dark front is behind the leading edge.
            return face < darkLimit && (!brawl || wallSums[x] - wallSums[x - faceWidth] - face > 18 * faceWidth * faceHeight);
        }
    }

    public void Reset()
    {
        playerX = brawl ? 475 : 600;
        playerY = 350;
        ground = null;
        prior = null;
        previous = null;
        priorPit = null;
        lastJump = 0;
        speed = 0;
        LastDodge = null;
        BrawlHazardAhead = false;
        brawlHazardObserved = false;
        brawlHazardUntil = 0;
    }

    public void Dispose()
    {
        foreach (var (image, _, _) in spikeTemplates) image.Dispose();
        seaBgr.Dispose();
        seaHsv.Dispose();
        spikeScores.Dispose();
        contours.Dispose();
        center.Dispose();
        stats.Dispose();
        labels.Dispose();
        orange.Dispose();
        ownedGray.Dispose();
    }
}
