using System.Diagnostics;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class VisionPerformanceReplay
{
    // These are the same local captures used by the navigation and friend-rice regressions.
    private const string Friends = "2026-12-10/friend-rice-185/";
    private static readonly (string Path, GameScene Scene)[] Pages =
    [
        (Friends + "home.png", GameScene.Home),
        (Friends + "friends.png", GameScene.Friends),
        (Friends + "inbox.png", GameScene.RiceInbox),
        (Friends + "friends-return.png", GameScene.Friends),
        ("2026-12-09/rank-exit-152/live-101329.png", GameScene.RankTasks),
        ("2026-12-12/race-settlement/hall-185.png", GameScene.Hall)
    ];

    public static object Verify(string repository, string assets, int rounds, string suite)
    {
        if (rounds is < 1 or > 100) throw new ArgumentOutOfRangeException(nameof(rounds));
        if (suite is not ("all" or "navigation" or "regional" or "cards"))
            throw new ArgumentException("Expected --suite all, navigation, regional or cards.");
        string root = Path.Combine(repository, "tests/fixtures/evidence");
        return new
        {
            verified = true, rounds,
            navigation = suite is "all" or "navigation" ? Navigation(root, assets, rounds) : null,
            regional = suite is "all" or "regional" ? Regional(root, assets, rounds) : null,
            cards = suite is "all" or "cards" ? Cards(root, assets, rounds) : null
        };
    }

    private static Mat Read(string path)
    {
        var image = Cv2.ImRead(path);
        if (!image.Empty() && image.Size() == new Size(FrameLoop.Width, FrameLoop.Height)) return image;
        image.Dispose();
        throw new InvalidDataException($"Missing or invalid 1280x720 frame: {path}");
    }

    private static object Navigation(string root, string assets, int rounds)
    {
        var captures = Pages.Select(page =>
        {
            using var image = Read(Path.Combine(root, page.Path));
            return SimulationReplay.ToCapture(image);
        }).ToArray();

        using var navigation = new TaskMenuNavigation(assets);
        using var reader = new GameScreenReader(assets, friends: true);
        using var upright = new Mat();
        long sequence = 0;
        var daily = Measure(false);
        var menu = Measure(true);
        return new { daily, menu };

        object Measure(bool useNavigation)
        {
            List<double> changed = [], repeated = [];
            for (int round = 0; round <= rounds; round++)
            for (int i = 0; i < captures.Length; i++)
            {
                // Inbox is handled by FriendRice, not the cross-activity navigator.
                if (useNavigation && Pages[i].Scene == GameScene.RiceInbox) continue;
                for (int repeat = 0; repeat < 2; repeat++)
                {
                    var stamp = new FrameStamp(++sequence, 1, Qpc.Now);
                    long started = Stopwatch.GetTimestamp();
                    GameScreen screen = default;
                    if (useNavigation) navigation.Recognize(stamp, captures[i]);
                    else screen = reader.ReadMuMu(stamp, captures[i], upright);
                    double ms = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    bool correct = useNavigation
                        ? navigation.EntryDiagnostic.StartsWith($"页面={Pages[i].Scene}，", StringComparison.Ordinal)
                        : screen.Scene == Pages[i].Scene && screen.Frame == stamp;
                    if (!correct)
                        throw new InvalidDataException($"{Pages[i].Path}: expected {Pages[i].Scene}, got " +
                            (useNavigation ? navigation.EntryDiagnostic : screen.Scene.ToString()));
                    if (round != 0) (repeat == 0 ? changed : repeated).Add(ms);
                }
            }
            return new { changed = Summary(changed), repeated = Summary(repeated), all = Summary([.. changed, .. repeated]) };
        }
    }

    // Exercise the no-settlement path while battle effects vary. The production
    // caller has already converted the current frame to gray before these checks.
    private static object Regional(string root, string assets, int rounds)
    {
        string[] paths = ["2026-12-06/family-war-152-live/battle-running.png",
            "2026-12-14/training185-combat/boss-cast.png", "2026-12-14/snow-multi/battle.png"];
        using var reader = new RegionalBossResultReader(assets);
        List<Mat> images = [], grays = [];
        try
        {
            foreach (string path in paths)
            {
                using var bgr = Read(Path.Combine(root, path));
                images.Add(bgr.CvtColor(ColorConversionCodes.BGR2RGBA));
                grays.Add(images[^1].CvtColor(ColorConversionCodes.RGBA2GRAY));
            }
            List<double> samples = [];
            for (int round = 0; round <= rounds; round++)
            for (int pass = 0; pass < 8; pass++)
            for (int i = 0; i < images.Count; i++)
            {
                long start = Stopwatch.GetTimestamp();
                bool settled = reader.Defeat(images[i], grays[i]) || reader.Victory(images[i], grays[i]);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                if (settled) throw new InvalidDataException($"False battle settlement: {paths[i]}");
                if (round != 0) samples.Add(ms);
            }
            return Summary(samples);
        }
        finally
        {
            foreach (var image in images) image.Dispose();
            foreach (var gray in grays) gray.Dispose();
        }
    }

    private static object Cards(string root, string assets, int rounds)
    {
        string[] names = ["cards-live", "empty", "fast-guard-final/final", "fast-mix-final/final",
            "fast-white-final/final", "five-purple-one-yellow", "full-live", "mixed-shield-equipped",
            "mixed-shield-in-stock", "refill-final-six-white/final", "refill-mix-accepted/final",
            "six-white", "special/inv0", "special/six-empty-speed", "special/verify-fast-guard", "special/wind-back"];
        using var reader = new FamilyAbyssCardVision(assets);
        reader.RequireTemplates();
        List<Mat> images = [];
        try
        {
            foreach (string name in names)
            {
                using var bgr = Read(Path.Combine(root, "2026-12-02/185-family-cards", name + ".png"));
                images.Add(bgr.CvtColor(ColorConversionCodes.BGR2BGRA));
            }
            List<double> samples = [];
            for (int round = 0; round <= rounds; round++)
            for (int i = 0; i < images.Count; i++)
            {
                long start = Stopwatch.GetTimestamp();
                var panel = reader.Read(images[i]);
                double ms = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                bool empty = names[i] is "cards-live" or "empty" or "special/six-empty-speed";
                if (panel.Page != FamilyAbyssCardVision.PageKind.Panel || panel.Slots.Length != 6 ||
                    panel.Inventory.Length != 6 || panel.Slots.Any(slot => (slot.Quality == FamilyAbyssCardVision.Grade.Empty) != empty) ||
                    panel.Auto != (empty ? FamilyAbyssCardVision.DetailAction.Equip : FamilyAbyssCardVision.DetailAction.Remove))
                    throw new InvalidDataException($"Unexpected card panel: {names[i]}");
                if (round != 0) samples.Add(ms);
            }
            return Summary(samples);
        }
        finally
        {
            foreach (var image in images) image.Dispose();
        }
    }

    internal static object Summary(List<double> values)
    {
        values.Sort();
        return new { count = values.Count, meanMs = values.Average(), p50Ms = values[(values.Count - 1) / 2],
            p95Ms = values[(int)Math.Ceiling(.95 * values.Count) - 1] };
    }
}
