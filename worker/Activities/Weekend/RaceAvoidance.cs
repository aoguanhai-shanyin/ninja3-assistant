using System.Runtime.Intrinsics;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RaceAvoidance(bool brawl = false, string? spikeImage = null, bool cameraTerrain = false,
    bool multiplayer = false) : IDisposable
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
    private readonly Mat spikeGrid = new();
    private readonly Mat seaHsv = new();
    private readonly Mat seaBgr = new();
    private const int SpikeBlock = 2;
    private readonly Spike[] spikeTemplates = LoadSpikes(spikeImage);
    private readonly float[] scratch = new float[Columns];
    private readonly int[] wallSums = new int[FrameLoop.Width + 1];
    private int playerX = brawl ? 475 : 600, playerY = 350;
    private int? ground;
    private string? prior;
    private long lastJump;
    private (string Kind, int Distance, long Time)? previous;
    private (int Distance, long Time)? priorPit;
    private double speed;
    private int crossingLead, gapLead;
    private long clearSince;
    internal bool CrossingSameGap => crossingLead != 0;

    // Update the latch only after the touch loop has accepted a real crossing.
    internal void PitSubmitted()
    {
        if (!multiplayer || LastDodge != "pit") return;
        crossingLead = gapLead;
        clearSince = 0;
    }
    private bool brawlHazardObserved;
    private long brawlHazardUntil;
    public string? LastDodge { get; private set; }
    public bool TerrainHazardAhead { get; private set; }
    internal bool RaceGapAhead { get; private set; }
    public bool BrawlHazardAhead => TerrainHazardAhead;
    internal bool ContinuousRoomFloor { get; private set; }

    internal ScreenPoint ReadPlayer(Mat frame)
    {
        TrackPlayer(frame);
        return new(playerX, playerY);
    }

    public ScreenPoint? Dodge(Mat frame, WeekendPeak[] peaks, long at, Mat? uprightGray = null, ScreenPoint? cameraRunner = null)
    {
        LastDodge = null;
        bool brawlHazard = false;
        bool deepReef = false, fastApproach = false;
        int? pitDistance = null;
        gapLead = 0;
        if (uprightGray is null) Cv2.CvtColor(frame, ownedGray, ColorConversionCodes.RGBA2GRAY);
        Mat gray = uprightGray ?? ownedGray;
        if (cameraRunner is { } runner) (playerX, playerY) = (runner.X, runner.Y);
        else TrackPlayer(frame);
        int before = Math.Max(38, (playerX - 240) / 4), end = Math.Max(before + 12, (playerX - 70) / 4);
        bool useApproach = brawl || cameraTerrain || cameraRunner.HasValue;
        int groundRows = useApproach ? BrawlGroundRows : GroundRows;
        float best = -1, close = -1;
        int row = 0, closeRow = 0;
        int firstGroundRow = Math.Max(0, (playerY + 45 - (FirstGroundY - 15) + 1) / 2);
        MakeContrast(gray, before, end, firstGroundRow, groundRows);
        for (int i = firstGroundRow; i < groundRows; i++)
        {
            int y = FirstGroundY + 2 * i - 15;
            float value = GroundContrast(i, before, end);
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
        int? roomFloor = cameraTerrain ? FindRoomFloor(frame) : null;
        ContinuousRoomFloor = roomFloor.HasValue;
        if (ContinuousRoomFloor)
        {
            brawlHazardUntil = 0;
            floor = roomFloor.GetValueOrDefault();
        }
        ground = floor;
        string? hazard = null;
        bool duck = false;
        bool dropFace = false;
        bool tallRoof = cameraTerrain && !brawl && !cameraRunner.HasValue && !ContinuousRoomFloor &&
            FindTallRoof(gray, playerX) is not null;
        if (best > 15 && !ContinuousRoomFloor)
        {
            int missing = 0, start = Math.Min(useApproach ? 980 : 1000, playerX + (useApproach ? 60 : 100));
            int span = useApproach ? 300 : 240;
            float ledge = Math.Max(15, best * .25f);
            int forwardRow = (cameraTerrain || cameraRunner.HasValue) ? (floor - 285) / 2 : row;
            int firstRow = Math.Max(0, forwardRow - 35), lastRow = Math.Min(groundRows, forwardRow + 36);
            MakeContrast(gray, start / 4, (start + span) / 4, firstRow, lastRow);
            for (int x = start; x <= start + span - 30; x += 30)
            {
                bool supported = false;
                for (int i = firstRow; i < lastRow; i++)
                    if (GroundContrast(i, x / 4, (x + 30) / 4) >= ledge)
                    {
                        supported = true;
                        break;
                    }
                missing = supported ? 0 : missing + 1;
                if (missing >= 2)
                {
                    brawlHazard = useApproach;
                    if (useApproach) pitDistance = x - 30 - playerX;
                    else if (!multiplayer || !ContinuousPier(frame, playerX))
                    {
                        hazard = "pit";
                        gapLead = x - 30 - playerX;
                    }
                    break;
                }
            }
            // A tall dark wall hides the ledge behind it.
            if (Wall(gray, floor, start, useApproach))
                hazard = "wall";
            if (brawl && hazard != "pit" && FindSpike(gray, floor, playerX) is { } spike)
            {
                brawlHazard = true;
                if (spike.X - playerX <= 210) hazard = "spike";
            }
        }
        if (useApproach && !ContinuousRoomFloor && FindForwardDrop(gray, playerX) is { } drop)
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
        TerrainHazardAhead = at < brawlHazardUntil;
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
        // A tall foreground roof has a bright cap and a vertical drop much taller
        // than the normal wall scan. Do not wait for the closer floor-based rule.
        bool roofGap = cameraTerrain && !brawl && !cameraRunner.HasValue && !ContinuousRoomFloor &&
            !tallRoof && FindRoofGap(frame, playerX);
        RaceGapAhead = roofGap || hazard == "pit" || dropFace || pitDistance is <= 220;
        if (tallRoof) hazard = "roof";
        else if (roofGap) hazard = "roof-gap";
        // A weak edge under the same rope can persist for seconds. Replacing
        // the skating plan every 320 ms starves the slide and the skill finger.
        // Rearm on stable clear ground or a separate, farther leading edge.
        if (multiplayer && crossingLead != 0)
        {
            if (hazard != "pit")
            {
                // Two samples may be only 17 ms apart at 60 Hz. Require
                // clear ground to persist across the brief foreground flash.
                if (clearSince == 0) clearSince = at;
                else if (at - clearSince >= Qpc.Milliseconds(40)) crossingLead = 0;
            }
            else
            {
                clearSince = 0;
                if (gapLead >= crossingLead + 120) crossingLead = 0;
                else crossingLead = Math.Min(crossingLead, gapLead);
            }
        }
        bool repeated = hazard == prior;
        prior = hazard;
        if (hazard == "pit" && CrossingSameGap) return null;
        bool doubleJump = hazard is "pit" or "roof" or "roof-gap" || brawl && hazard == "spike";
        if ((!repeated && !tallRoof && !roofGap && !(fastApproach && hazard == "pit")) || hazard is null ||
            at - lastJump < Qpc.Milliseconds(doubleJump ? 320 : 550))
            return null;
        lastJump = at;
        LastDodge = hazard;
        return duck && !tallRoof && !roofGap ? new(190, 630) : new(1090, 630);
        float GroundContrast(int row, int from, int to)
        {
            if (!cameraRunner.HasValue) return Median(row, from, to);
            // The fixed dungeon camera needs the platform, not a player search or a full median sort.
            float total = 0;
            for (int x = from; x < to; x++)
                total += Math.Clamp(contrast[row * Columns + x], -30f, 55f);
            return total / (to - from);
        }

    }

    // On the beach a palm or the left control can hide the contrast edge.
    // Require planks and a supporting beam across the runner's whole approach,
    // with open water on both sides. A water-filled break still needs a jump.
    private static bool ContinuousPier(Mat rgba, int runner)
    {
        if (runner < 24 || runner + 360 >= rgba.Width || rgba.Height != FrameLoop.Height) return false;
        var rows = rgba.AsRows<Vec4b>();
        for (int y = 240; y <= 590; y += 4)
        {
            int beams = 0, absent = 0, seaAbove = 0, seaBelow = 0;
            for (int i = 0; i < 17; i++)
            {
                int x = runner - 24 + 24 * i;
                var deck = rows[y + 10][x];
                var basePixel = rows[y + 25][x];
                if ((Plank(deck) || Plank(rows[y][x])) &&
                    basePixel.Item0 < 35 && basePixel.Item1 < 75 && basePixel.Item2 < 100)
                {
                    beams++;
                    absent = 0;
                }
                else if (i >= 3 && (++absent >= 3 || Water(deck) && Water(basePixel)))
                    break;

                if (Water(rows[y - 24][x])) seaAbove++;
                if (Water(rows[y + 50][x])) seaBelow++;
                if (i == 16 && beams >= 11 && seaAbove >= 7 && seaBelow >= 6) return true;
            }
        }
        return false;

        static bool Plank(Vec4b p) => p.Item0 < 25 && p.Item1 is >= 50 and <= 134 &&
            p.Item2 is >= 65 and <= 155 && p.Item2 - p.Item1 is >= 5 and <= 27;

        static bool Water(Vec4b p) => p.Item0 < 65 && p.Item1 > 128 && p.Item2 > 165 && p.Item2 - p.Item1 >= 15;
    }

    internal static unsafe int? FindRoomFloor(Mat rgba)
    {
        // The silhouette rooms have lit paper behind a continuous dark deck.
        // Demand the same warm-to-dark seam across current and forward lanes;
        // a single column, lamp or a dark doorway must not cancel gap checks.
        if (rgba.Rows != FrameLoop.Height || rgba.Cols != FrameLoop.Width || rgba.Type() != MatType.CV_8UC4)
            return null;
        if (Lit(rgba, 400, 380) + Lit(rgba, 560, 380) + Lit(rgba, 720, 380) < 13 &&
            Lit(rgba, 400, 430) + Lit(rgba, 560, 430) + Lit(rgba, 720, 430) < 13)
            return null;
        for (int y = 476; y < 590; y += 3)
        {
            int supported = 0;
            bool current = false, ahead = false;
            for (int x = 400; x < 960; x += 80)
            {
                if (Dark(rgba, x, y + 8) < 12 || Dark(rgba, x, y + 19) < 12 ||
                    Math.Max(Lit(rgba, x, y - 6), Lit(rgba, x, y - 13)) < 10 ||
                    Math.Max(Lit(rgba, x, y - 65), Lit(rgba, x, y - 75)) < 10)
                    continue;
                supported++;
                current |= x is 480 or 560;
                ahead |= x is 800 or 880;
                if (supported >= 5 && current && ahead) return y;
            }
        }
        return null;

        static int Lit(Mat image, int x, int y)
        {
            var pix = (Vec4b*)image.Ptr(y);
            int count = 0;
            for (int end = x + 80; x < end; x += 4)
            {
                Vec4b p = pix[x];
                if (p.Item0 >= 160 && p.Item1 >= 105 &&
                    p.Item0 >= p.Item2 + 38 && p.Item1 >= p.Item2 + 19) count++;
            }
            return count;
        }

        static int Dark(Mat image, int x, int y)
        {
            var pix = (Vec4b*)image.Ptr(y);
            int count = 0;
            for (int end = x + 80; x < end; x += 4)
            {
                Vec4b p = pix[x];
                if (p.Item0 <= 48 && p.Item1 <= 48 && p.Item2 <= 48) count++;
            }
            return count;
        }
    }

    internal bool HasSkateLanding(Mat gray) => ContinuousRoomFloor || HasLandingDeck(gray, playerX);

    internal static unsafe bool HasLandingDeck(Mat gray, int runner)
    {
        if (gray.Width != FrameLoop.Width || gray.Height != FrameLoop.Height || gray.Type() != MatType.CV_8UC1)
            return false;
        byte* data = (byte*)gray.Data;
        long stride = gray.Step();
        for (int y = 430; y < 646; y += 3)
        {
            int supports = 0;
            for (int x = runner - 40; x < runner + 160; x += 29)
            {
                int peak = 0, below = 0;
                for (int v = y - 6; v <= y + 6; v += 3)
                for (int u = x - 5; u <= x + 5; u += 5)
                    peak = Math.Max(peak, *(data + v * stride + u));
                for (int v = y + 12; v < y + 32; v += 4)
                for (int u = x - 5; u <= x + 5; u += 5)
                    below += *(data + v * stride + u);
                if (peak >= 92 && below <= 15 * 122 && peak * 15 - below >= 15 * 29)
                    supports++;
            }
            if (supports >= 6) return true;
        }
        return false;
    }

    internal static unsafe int? FindTallRoof(Mat gray, int runner)
    {
        if (gray.Width != FrameLoop.Width || gray.Height != FrameLoop.Height || gray.Type() != MatType.CV_8UC1)
            return null;
        for (int x = runner + 47; x <= Math.Min(1044, runner + 300); x += 4)
        {
            int face = 0, bottom = 0;
            for (int y = 417; y < 542; y += 5)
            {
                byte* row = (byte*)gray.Ptr(y);
                // Bright on the approaching side, solid shadow on the other.
                int left = row[x - 30] + row[x - 22] + row[x - 14];
                int right = row[x + 13] + row[x + 23] + row[x + 33];
                if (left <= 3 * 33 || right >= 3 * 20) continue;
                face++;
                if (y >= 477) bottom++;
            }
            if (face < 19 || bottom < 8) continue;
            for (int y = 245; y < 434; y += 2)
            {
                int cap = 0;
                for (int u = x + 21; u < x + 112; u += 14)
                {
                    int peak = 0;
                    for (int v = y - 3; v <= y + 6; v++)
                        peak = Math.Max(peak, ((byte*)gray.Ptr(v))[u]);
                    int shade = ((byte*)gray.Ptr(y + 8))[u] + ((byte*)gray.Ptr(y + 11))[u] +
                        ((byte*)gray.Ptr(y + 14))[u];
                    if (peak >= 106 && peak * 3 >= shade + 3 * 23) cap++;
                }
                if (cap >= 5) return x;
            }
        }
        return null;
    }

    internal static unsafe bool FindRoofGap(Mat rgba, int runner)
    {
        // Curved black eaves do not produce the vertical edge of a rock cliff.
        // Require a dark near surface and a sustained, open blue drop in front.
        if (rgba.Width != FrameLoop.Width || rgba.Height != FrameLoop.Height || rgba.Type() != MatType.CV_8UC4)
            return false;
        byte* data = (byte*)rgba.Data;
        long stride = rgba.Step();
        for (int x = runner + 60; x <= Math.Min(916, runner + 310); x += 12)
        for (int y = 460; y <= 650; y += 10)
        {
            int dark = 0;
            for (int v = y; v < y + 30; v += 6)
            {
                var row = (Vec4b*)(data + v * stride);
                for (int u = x - 77; u < x - 27; u += 9)
                    if (WeekendVision.Maximum(row[u]) < 66) dark++;
            }
            if (dark < 19) continue;
            if (Blue(x + 15, x + 84, y, y + 54) >= 28 &&
                Blue(x + 27, x + 78, y + 38, Math.Min(FrameLoop.Height, y + 77)) >= 13)
                return !ContinuousAccelerationDeck();
        }
        return false;

        bool ContinuousAccelerationDeck()
        {
            // The sky may show behind a perfectly solid lower blue-arrow lane.
            // Reject it only when the high-contrast tiles span both sides of the runner.
            for (int y = 455; y <= 670; y += 4)
            {
                int lanes = 0;
                for (int x = 390; x <= 978; x += 84)
                {
                    int marks = 0;
                    for (int v = y; v < y + 20; v += 4)
                    {
                        var row = (Vec4b*)(data + v * stride);
                        for (int u = x; u < x + 78; u += 4)
                        {
                            Vec4b p = row[u];
                            if (p.Item2 >= 180 && p.Item1 >= 148 && p.Item0 <= 175 &&
                                p.Item2 - p.Item0 >= 33 && p.Item1 - p.Item0 >= 23) marks++;
                        }
                    }
                    if (marks >= 12) lanes++;
                }
                if (lanes >= 6) return true;
            }
            return false;
        }

        int Blue(int left, int right, int top, int bottom)
        {
            int count = 0;
            for (int v = top; v < bottom; v += 8)
            {
                var row = (Vec4b*)(data + v * stride);
                for (int u = left; u < right; u += 12)
                {
                    Vec4b p = row[u];
                    if (p.Item2 >= 108 && p.Item1 >= 66 && p.Item0 <= 90 &&
                        p.Item1 - p.Item0 >= 20 && p.Item2 - p.Item1 >= 10) count++;
                }
            }
            return count;
        }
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

    private sealed record Spike(Mat Image, int OffsetX, int BaseY) : IDisposable
    {
        internal TemplatePreview Preview { get; } = new(Image, SpikeBlock);
        public void Dispose()
        {
            Preview.Dispose();
            Image.Dispose();
        }
    }

    private static Spike[] LoadSpikes(string? path)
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
            return new Spike(crop.Clone(), x, size.Item2 - y);
        }).ToArray();
    }

    internal ScreenPoint? FindSpike(Mat gray, int floor, int runnerX)
    {
        ScreenPoint? nearest = null;
        int left = runnerX + 12, right = Math.Min(1100, runnerX + 375);
        int top = Math.Max(150, floor - 160), bottom = Math.Min(625, floor + 30);
        if (spikeTemplates.Length == 0 || right <= left || bottom <= top) return null;
        using var strip = new Mat(gray, new Rect(left, top, right - left, bottom - top));
        TemplatePreview.Prepare(strip, spikeGrid, SpikeBlock);
        foreach (var spike in spikeTemplates)
        {
            var (template, offsetX, baseY) = spike;
            int y = Math.Max(top, floor - 23 - baseY);
            int end = Math.Min(bottom, floor + 33 - baseY + template.Height);
            if (right - left < template.Width || end - y < template.Height) continue;
            if (!spike.Preview.MayMatch(spikeGrid, new Rect(0, y - top, right - left, end - y), spikeScores, .83))
                continue;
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
        if (firstRow >= lastRow) return;
        if (from < 0 || to < from || to > Columns || to > gray.Cols / 4)
            throw new ArgumentOutOfRangeException(nameof(to));
        if (firstRow < 0 || lastRow > BrawlGroundRows)
            throw new ArgumentOutOfRangeException(nameof(lastRow));
        // The first sample uses [y-20,y-5), the last uses [y+15,y+40).
        // Reset just this window's prefix, even when it overlaps the last frame.
        int start = SampleTop + 2 * firstRow;
        int limit = FirstGroundY + 2 * (lastRow - 1) + 40;
        Array.Clear(sum, (start - SampleTop) * Columns + from, to - from);
        var rows = gray.AsRows<byte>();
        fixed (int* prefix = sum)
        fixed (float* values = contrast)
        {
            for (int y = start; y < limit; y++)
            {
                int* previousRow = prefix + (y - SampleTop) * Columns;
                int* next = previousRow + Columns;
                fixed (byte* line = rows[y])
                {
                    int x = from;
                    // Each column samples the first byte of four gray pixels.
                    if (Vector256.IsHardwareAccelerated && BitConverter.IsLittleEndian)
                        for (; x + 8 <= to; x += 8)
                        {
                            var pixels = Vector256.Load((int*)(line + 4 * x)) & Vector256.Create(255);
                            (Vector256.Load(previousRow + x) + pixels).Store(next + x);
                        }
                    for (; x < to; x++) next[x] = previousRow[x] + line[4 * x];
                }
            }
            for (int i = firstRow; i < lastRow; i++)
            {
                int* top = prefix + 2 * i * Columns;
                int* lower = top + 35 * Columns;
                float* result = values + i * Columns;
                int x = from;
                if (Vector256.IsHardwareAccelerated)
                    for (; x + 8 <= to; x += 8)
                    {
                        var upperSum = Vector256.Load(top + 15 * Columns + x) - Vector256.Load(top + x);
                        var lowerSum = Vector256.Load(lower + 25 * Columns + x) - Vector256.Load(lower + x);
                        var diff = Vector256.ConvertToSingle(upperSum) / 15f - Vector256.ConvertToSingle(lowerSum) / 25f;
                        diff.Store(result + x);
                    }
                for (; x < to; x++)
                    result[x] = (top[15 * Columns + x] - top[x]) / 15f - (lower[25 * Columns + x] - lower[x]) / 25f;
            }
        }
    }

    private float Median(int row, int from, int to)
    {
        Span<float> slice = scratch.AsSpan(0, to - from);
        contrast.AsSpan(row * Columns + from, to - from).CopyTo(slice);
        slice.Sort();
        return (slice[(slice.Length - 1) / 2] + slice[slice.Length / 2]) / 2;
    }

    // Build the same amber/lime mask as the scalar predicate in one pass.
    // The last batch can overlap its predecessor, but never crosses a row.
    internal static unsafe void PlayerMask(Mat region, Mat mask, bool brawl)
    {
        if (region.Type() != MatType.CV_8UC4)
            throw new ArgumentException("Expected RGBA pixels.", nameof(region));
        int width = region.Width, height = region.Height;
        mask.Create(height, width, MatType.CV_8UC1);
        var source = region.AsRows<Vec4b>();
        var output = mask.AsRows<byte>();
        for (int y = 0; y < height; y++)
        {
            var pixels = source[y];
            var row = output[y];
            if (Vector256.IsHardwareAccelerated && BitConverter.IsLittleEndian && width >= 8)
            {
                fixed (Vec4b* line = pixels)
                fixed (byte* target = row)
                for (int start = 0; start < width; start += 8)
                {
                    int x = Math.Min(start, width - 8);
                    var rgba = Vector256.Load((int*)(line + x));
                    var r = rgba & Vector256.Create(255);
                    var g = (rgba >>> 8) & Vector256.Create(255);
                    var b = (rgba >>> 16) & Vector256.Create(255);
                    var keep = Vector256.GreaterThan(r, Vector256.Create(149)) &
                        Vector256.GreaterThan(g, Vector256.Create(brawl ? 94 : 39)) &
                        Vector256.LessThan(b, Vector256.Create(126));
                    var tint = Vector256.GreaterThan(r * 20, g * 21) & Vector256.GreaterThan(g, b);
                    if (brawl)
                        tint |= Vector256.GreaterThanOrEqual(g, r) & Vector256.GreaterThan(r - b, Vector256.Create(49)) &
                            Vector256.GreaterThan(g - b, Vector256.Create(64));
                    else
                        keep &= Vector256.LessThan(g, Vector256.Create(241));
                    var match = (keep & tint).AsUInt32();
                    var shorts = Vector128.Narrow(match.GetLower(), match.GetUpper());
                    Vector128.Narrow(shorts, shorts).GetLower().Store(target + x);
                }
                continue;
            }
            for (int x = 0; x < width; x++)
            {
                var p = pixels[x];
                bool color = p.Item0 >= 150 && p.Item2 <= 125 &&
                    (brawl ? p.Item1 >= 95 : p.Item1 is >= 40 and <= 240);
                bool amber = p.Item0 * 20 > p.Item1 * 21 && p.Item1 > p.Item2;
                bool lime = brawl && p.Item1 >= p.Item0 && p.Item0 - p.Item2 >= 50 && p.Item1 - p.Item2 >= 65;
                row[x] = color && (amber || lime) ? (byte)255 : (byte)0;
            }
        }
    }

    // This mountain stretch contains several rows of tall, equally spaced black
    // needles. The distance pointer rules out similar verticals in the bamboo forest.
    internal static bool HasMountainNeedles(Mat rgba, int progress)
    {
        if (progress is < 578 or > 621) return false;
        var rows = rgba.AsRows<Vec4b>();
        int previous = 0, width = 0;
        for (int x = 324; x < 1004; x++)
        {
            if (WeekendVision.Maximum(rows[405][x]) < 42)
            {
                int dark = 0;
                for (int y = 315; y <= 465; y += 10)
                    if (WeekendVision.Maximum(rows[y][x]) < 42) dark++;
                if (dark >= 12)
                {
                    width++;
                    continue;
                }
            }
            if (width is >= 4 and <= 14)
            {
                int center = x - (width + 1) / 2;
                if (center - previous is >= 69 and <= 92)
                    return WeekendVision.Share(rgba, new(135, 124, 955, 301), static p =>
                        p.Item2 > 108 && p.Item2 > p.Item1 + 19 && p.Item1 > p.Item0 + 24, 12) >= .55;
                previous = center;
            }
            width = 0;
        }
        return false;
    }

    internal static Rect PlayerRegion(Mat mask)
    {
        var box = Cv2.BoundingRect(mask);
        if (box.Width < 6 || box.Height < 2) return default;
        // Keep the original 2x2 component blocks, including at the last row or column.
        return Rect.FromLTRB(box.X & ~1, box.Y & ~1,
            Math.Min(mask.Width, (box.Right + 1) & ~1), Math.Min(mask.Height, (box.Bottom + 1) & ~1));
    }

    internal static ScreenPoint? FindRaceHealthBar(Mat rgba, bool includeUpper = false)
    {
        if (rgba.Type() != MatType.CV_8UC4 || rgba.Width != FrameLoop.Width || rgba.Height != FrameLoop.Height)
            return null;
        var rows = rgba.AsRows<Vec4b>();
        ScreenPoint? found = null;
        int foundLeft = 0;
        // Sample the yellow-green core first. Only inspect the outline near a plausible seed.
        for (int y = includeUpper ? 79 : 112; y < 590; y += 3)
        {
            var row = rows[y];
            for (int x = 220; x < 860; x += 8)
            {
                var p = row[x];
                if (p.Item0 < 159 || p.Item1 < 152 || p.Item2 > 135 ||
                    p.Item0 - p.Item2 < 78 || p.Item1 - p.Item2 < 78) continue;
                int above = 2, below = 2;
                while (above <= 5 && WeekendVision.Maximum(rows[y - above][x]) > 118) above++;
                if (above > 5) continue;
                while (below <= 6 && WeekendVision.Maximum(rows[y + below][x]) > 118) below++;
                if (below > 6) continue;
                int left = x - 1;
                while (left >= x - 57 && WeekendVision.Maximum(row[left]) > 160) left--;
                if (left < x - 57) continue;
                if (found is { } priorBar && Math.Abs(foundLeft - left) <= 3 && Math.Abs(priorBar.Y - y) <= 9)
                    continue;
                if (ReadRaceBar(rows, left, y) is not { } bar) continue;
                // Two distinct bars cannot be attributed to the local player from this frame.
                if (found.HasValue) return null;
                found = bar;
                foundLeft = left;
            }
        }
        return found;
    }

    private static ScreenPoint? ReadRaceBar(MatRowAccessor<Vec4b> rows, int left, int y)
    {
        int top = DarkEdge(rows, left, y - 6), bottom = DarkEdge(rows, left, y + 2);
        if (top < 0 || bottom < 0 || bottom - top is < 6 or > 11) return null;
        int middle = (top + bottom) / 2, fill = 0;
        // The outline survives a hit or a flash even when a few core samples are discolored.
        for (int line = middle - 1; line <= middle + 1; line++)
        {
            var row = rows[line];
            for (int x = left + 4; x <= left + 36; x += 4)
            {
                var p = row[x];
                if (p.Item0 >= 156 && p.Item1 >= 148 && p.Item2 <= 140 &&
                    p.Item0 - p.Item2 >= 70 && p.Item1 - p.Item2 >= 63) fill++;
            }
        }
        if (fill < 23) return null;
        for (int right = left + 39; right <= left + 57; right++)
        {
            int dark = 0;
            for (int line = middle - 1; line <= middle + 1; line++)
                if (WeekendVision.Maximum(rows[line][right]) <= 160) dark++;
            if (dark >= 2) return new ScreenPoint((left + right) / 2, top);
        }
        return null;

        static int DarkEdge(MatRowAccessor<Vec4b> pixels, int x, int start)
        {
            int best = 6, edge = -1;
            for (int line = start; line < start + 5; line++)
            {
                var row = pixels[line];
                int dark = 0;
                for (int col = x + 4; col <= x + 36; col += 4)
                    if (WeekendVision.Maximum(row[col]) <= 118) dark++;
                if (dark <= best) continue;
                (best, edge) = (dark, line);
                if (best == 9) break;
            }
            return edge;
        }
    }

    private void TrackPlayer(Mat frame)
    {
        // Same-screen camera keeps the runner near center; scenery can imitate an HUD marker.
        if (cameraTerrain && !brawl) return;
        if (multiplayer && !brawl && FindRaceHealthBar(frame) is { } bar)
        {
            (playerX, playerY) = (bar.X, bar.Y);
            return;
        }
        Rect area = brawl ? new(220, 112, 580, 438) : new(220, 160, 580, 430);
        using var roi = new Mat(frame, area);
        PlayerMask(roi, orange, brawl);
        var full = new Rect(0, 0, area.Width, area.Height);
        var region = brawl ? full : PlayerRegion(orange);
        if (region.Width == 0) return;
        if (!TrackComponents(roi, area, region))
            TrackComponents(roi, area, full);
    }

    private unsafe bool TrackComponents(Mat roi, Rect area, Rect region)
    {
        bool cropped = region.Width != area.Width || region.Height != area.Height;
        using var mask = cropped ? orange.SubMat(region) : null;
        // Reuse a fixed label buffer even as the foreground moves and changes size.
        if (cropped) labels.Create(area.Height, area.Width, MatType.CV_32SC1);
        using var localLabels = cropped ? labels.SubMat(region) : null;
        int count = Cv2.ConnectedComponentsWithStats(mask ?? orange, localLabels ?? labels, stats, center);
        var components = stats.AsRows<int>();
        double best = double.PositiveInfinity;
        ScreenPoint? found = null;
        for (int i = 1; i < count; i++)
        {
            var box = components[i];
            // Test both dark edges in the original ROI, even outside the mask crop.
            int x = box[0] + region.X, y = box[1] + region.Y, w = box[2], h = box[3];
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
            // Label order can depend on the scan dimensions. Resolve ties on the full mask.
            if (cropped && cost == best) return false;
            if (cost < best)
            {
                best = cost;
                found = point;
            }
        }
        if (found is { } player)
            (playerX, playerY) = (player.X, player.Y);
        return true;
    }

    private unsafe bool Wall(Mat gray, int floor, int ahead, bool directionalWall)
    {
        // The line is only useful next to a 24×70 dark face. Test that exact condition before Canny/Hough.
        const int faceWidth = 24, faceHeight = 70, darkLimit = faceWidth * faceHeight * 85;
        int left = playerX + 35, top = Math.Max(150, floor - 150);
        int right = Math.Min(FrameLoop.Width, ahead + 240);
        int lastFace = ahead + 179, faceTop = floor - 65;
        int sumLeft = directionalWall ? left - faceWidth : left;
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
            return face < darkLimit && (!directionalWall || wallSums[x] - wallSums[x - faceWidth] - face > 18 * faceWidth * faceHeight);
        }
    }

    internal void ForgetTerrainContinuity()
    {
        prior = null;
        previous = null;
        priorPit = null;
        crossingLead = gapLead = 0;
        clearSince = 0;
        speed = 0;
        LastDodge = null;
    }

    public void Reset()
    {
        playerX = brawl ? 475 : 600;
        playerY = 350;
        ground = null;
        ForgetTerrainContinuity();
        lastJump = 0;
        TerrainHazardAhead = false;
        brawlHazardObserved = false;
        brawlHazardUntil = 0;
    }

    public void Dispose()
    {
        foreach (var spike in spikeTemplates) spike.Dispose();
        spikeGrid.Dispose();
        seaHsv.Dispose();
        seaBgr.Dispose();
        spikeScores.Dispose();
        contours.Dispose();
        center.Dispose();
        stats.Dispose();
        labels.Dispose();
        orange.Dispose();
        ownedGray.Dispose();
    }
}
