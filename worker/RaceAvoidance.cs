using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RaceAvoidance : IDisposable
{
    private const int Columns = FrameLoop.Width / 4;
    private const int GroundRows = 140;
    private const int FirstGroundY = 300;
    private const int SampleTop = FirstGroundY - 20;
    private const int SampleBottom = FirstGroundY + 2 * (GroundRows - 1) + 40;
    private readonly int[] sum = new int[(SampleBottom - SampleTop + 1) * Columns];
    private readonly float[] contrast = new float[GroundRows * Columns];
    private readonly Mat gray = new();
    private readonly Mat orange = new();
    private readonly Mat labels = new();
    private readonly Mat stats = new();
    private readonly Mat center = new();
    private readonly Mat contours = new();
    private readonly float[] scratch = new float[Columns];
    private int playerX = 600, playerY = 350;
    private int? ground;
    private string? prior;
    private long lastJump;
    private (string Kind, int Distance, long Time)? previous;
    private double speed;

    public ScreenPoint? Dodge(Mat frame, WeekendPeak[] peaks, long at)
    {
        Cv2.CvtColor(frame, gray, ColorConversionCodes.RGBA2GRAY);
        TrackPlayer(frame);
        int before = Math.Max(38, (playerX - 240) / 4), end = Math.Max(before + 12, (playerX - 70) / 4);
        float best = -1, close = -1;
        int row = 0, closeRow = 0;
        MakeContrast();
        for (int i = 0; i < GroundRows; i++)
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
        if (best > 15)
        {
            int missing = 0, start = Math.Min(1000, playerX + 100);
            for (int x = start; x <= start + 210; x += 30)
            {
                float edge = -1;
                for (int i = Math.Max(0, row - 35); i <= Math.Min(GroundRows - 1, row + 35); i++)
                    edge = Math.Max(edge, Median(i, x / 4, (x + 30) / 4));
                missing = edge < Math.Max(15, best * .25) ? missing + 1 : 0;
                if (missing >= 2)
                {
                    hazard = "pit";
                    break;
                }
            }
            if (hazard is null && Wall(floor, start))
                hazard = "wall";
        }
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
        if (!repeated || hazard is null || at - lastJump < Qpc.Milliseconds(hazard == "pit" ? 320 : 550))
            return null;
        lastJump = at;
        return duck ? new(190, 630) : new(1090, 630);
    }

    private unsafe void MakeContrast()
    {
        for (int y = SampleTop; y < SampleBottom; y++)
        {
            byte* line = (byte*)gray.Ptr(y);
            int a = (y - SampleTop) * Columns, b = a + Columns;
            for (int x = 0; x < Columns; x++)
                sum[b + x] = sum[a + x] + line[4 * x];
        }
        for (int i = 0; i < GroundRows; i++)
        {
            int y = FirstGroundY - SampleTop + 2 * i;
            for (int x = 0; x < Columns; x++)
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
        Rect area = new(220, 160, 580, 430);
        using var roi = new Mat(frame, area);
        Cv2.InRange(roi, new Scalar(150, 40, 0, 0), new Scalar(255, 240, 125, 255), orange);
        for (int y = 0; y < area.Height; y++)
        {
            Vec4b* pixels = (Vec4b*)roi.Ptr(y);
            byte* mask = (byte*)orange.Ptr(y);
            for (int x = 0; x < area.Width; x++)
                if (pixels[x].Item0 * 20 <= pixels[x].Item1 * 21 || pixels[x].Item1 <= pixels[x].Item2)
                    mask[x] = 0;
        }
        int count = Cv2.ConnectedComponentsWithStats(orange, labels, stats, center);
        double best = double.PositiveInfinity;
        ScreenPoint? found = null;
        for (int i = 1; i < count; i++)
        {
            int x = stats.At<int>(i, 0), y = stats.At<int>(i, 1), w = stats.At<int>(i, 2), h = stats.At<int>(i, 3);
            if (w is < 6 or > 30 || h is < 2 or > 5 || w < h * 1.5 || y == 0 || y + h >= area.Height)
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
            var point = new ScreenPoint(x + 234, y + 160);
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

    private bool Wall(int floor, int ahead)
    {
        int left = playerX + 35, top = Math.Max(150, floor - 150);
        int right = Math.Min(FrameLoop.Width, ahead + 240);
        using var sample = new Mat(gray, new Rect(left, top, right - left, floor + 12 - top));
        Cv2.Canny(sample, contours, 70, 150);
        foreach (var line in Cv2.HoughLinesP(contours, 1, Math.PI / 180, 30, 30, 7))
        {
            int x = Math.Min(line.P1.X, line.P2.X), y = Math.Max(line.P1.Y, line.P2.Y);
            if (Math.Abs(line.P1.X - line.P2.X) >= 8 || x >= ahead - left + 180 ||
                y <= sample.Rows - 35 || (x < ahead - left && Math.Abs(line.P1.Y - line.P2.Y) < 60))
                continue;
            var bounds = new Rect(left + x, floor - 65, 24, 70);
            using var edge = new Mat(gray, bounds);
            if (Cv2.Mean(edge).Val0 < 85)
                return true;
        }
        return false;
    }

    public void Reset()
    {
        playerX = 600;
        playerY = 350;
        ground = null;
        prior = null;
        previous = null;
        lastJump = 0;
        speed = 0;
    }

    public void Dispose()
    {
        contours.Dispose();
        center.Dispose();
        stats.Dispose();
        labels.Dispose();
        orange.Dispose();
        gray.Dispose();
    }
}
