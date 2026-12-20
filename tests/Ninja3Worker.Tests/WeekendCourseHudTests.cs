using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class WeekendCourseHudTests
{
    private const string Shots = "tests/fixtures/evidence/2026-12-19/race-152";
    private const string Menus = "tests/fixtures/evidence/2026-12-19/weekend-185";
    private const string Model = "dist/Ninja3Assistant/worker/assets";
    private static readonly (string Name, Rect Bounds, WeekendPhase Expected)[] Transitions =
    [
        ("race-result", new(1030, 645, 230, 65), WeekendPhase.Result),
        ("race-summary", new(580, 620, 140, 90), WeekendPhase.Summary),
        ("race-ready", new(510, 540, 270, 80), WeekendPhase.Ready),
        ("race-spectate-lobby", new(810, 610, 280, 78), WeekendPhase.Ranking),
    ];

    [Theory]
    [InlineData(8)]
    [InlineData(9)]
    [InlineData(12)]
    public void StartingWavesCannotStandInForTheJumpButton(int stripeHeight)
    {
        // A horizontal glint on the water covers 13–21% of the jump crop
        // before the HUD appears. The actual white glyph has a dark disk.
        using var image = new Mat(720, 1280, MatType.CV_8UC4, new Scalar(36, 185, 220, 255));
        Cv2.Rectangle(image, new Rect(1030, 625, 130, stripeHeight), Scalar.White, -1);
        Assert.False(WeekendVision.HasJumpGlyph(image, requireBacking: true));

        Cv2.Circle(image, new Point(1090, 630), 57, new Scalar(5, 63, 81, 255), -1);
        Assert.False(WeekendVision.HasJumpGlyph(image, requireBacking: true));
        Cv2.Line(image, new Point(1076, 649), new Point(1106, 610), Scalar.White, 12);
        Assert.True(WeekendVision.HasJumpGlyph(image, requireBacking: true));

        // A bright effect can cross the button after the start.
        Cv2.Circle(image, new Point(1090, 630), 57, new Scalar(124, 142, 223, 255), -1);
        Cv2.Line(image, new Point(1076, 649), new Point(1106, 610), Scalar.White, 12);
        Assert.True(WeekendVision.HasJumpGlyph(image));
    }

    [LocalFrames]
    public async Task RacingNeedsLiveControlsAndCourseEvidenceWhenTheTopMarkersFade()
    {
        string assets = Path.Combine(Root!, Model);
        using var model = await WeekendModel.Open(Path.Combine(assets, "weekend-matcher"), offlineCpu: true);
        using var running = Read("hud-running");
        long sequence = 0;
        foreach (string name in new[] { "hud-cave", "hud-bamboo" })
        {
            using var faded = Read(name);
            using var vision = new WeekendVision(assets, model);
            Assert.NotEqual(WeekendPhase.Race, Observe(faded).Phase);
            Assert.True(Observe(running).Scores.Racing);
            var next = Observe(faded);
            Assert.False(next.Scores.Racing);
            Assert.Equal(WeekendPhase.Race, next.Phase);
            Assert.True(next.ControlsVisible);
            Assert.False(next.GroundSlideVisible);
            Assert.NotEqual(WeekendPhase.Race, Observe(faded).Phase);
            if (name != "hud-cave") continue;

            Assert.True(Observe(running).Scores.Racing);
            Assert.True(Observe(faded, checkLanding: true).GroundSlideVisible);
            Assert.True(Observe(running).Scores.Racing);
            Assert.NotEqual(WeekendPhase.Race, Observe(faded, generation: 2).Phase);
            Assert.True(Observe(running).Scores.Racing);
            sequence += 7;
            Assert.NotEqual(WeekendPhase.Race, Observe(faded).Phase);
            foreach (var (cover, color) in new (Rect, Scalar)[]
            {
                (new(400, 35, 356, 19), Scalar.Black), (new(400, 59, 520, 8), Scalar.Black),
                (new(1010, 550, 180, 150), Scalar.Black), (new(1010, 550, 180, 150), Scalar.White),
                (new(500, 55, 400, 16), Scalar.White)
            })
            {
                using var missing = faded.Clone();
                Cv2.Rectangle(missing, cover, color, -1);
                Assert.Equal(WeekendPhase.Race, Observe(running).Phase);
                Assert.NotEqual(WeekendPhase.Race, Observe(missing).Phase);
                Assert.NotEqual(WeekendPhase.Race, Observe(faded).Phase);
            }

            // Keep the live HUD behind real menu cues, as on the first transition frame.
            foreach (var (menu, bounds, expected) in Transitions)
            {
                using var overlay = Read(menu, Menus);
                using var mixed = faded.Clone();
                using var source = new Mat(overlay, bounds);
                using var destination = new Mat(mixed, bounds);
                source.CopyTo(destination);
                Assert.Equal(WeekendPhase.Race, Observe(running).Phase);
                Assert.Equal(expected, Observe(mixed).Phase);
                Assert.NotEqual(WeekendPhase.Race, Observe(faded).Phase);
            }

            WeekendScreen Observe(Mat image, long generation = 1, bool checkLanding = false) => vision.Read(
                new(++sequence, generation, sequence * Qpc.Milliseconds(50)), image, checkLanding);
        }
    }

    private static Mat Read(string name, string folder = Shots)
    {
        using var bgr = Cv2.ImRead(Path.Combine(Root!, folder, name + ".png"));
        return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
    }

    private static string? Root
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
                if (File.Exists(Path.Combine(dir.FullName, "worker/Ninja3Worker.csproj"))) return dir.FullName;
            return null;
        }
    }

    private sealed class LocalFramesAttribute : FactAttribute
    {
        public LocalFramesAttribute()
        {
            if (Root is not { } root || !File.Exists(Path.Combine(root, Model, "weekend-matcher/template-match.onnx")) ||
                Transitions.Any(item => !File.Exists(Path.Combine(root, Menus, item.Name + ".png"))) ||
                new[] { "hud-running", "hud-cave", "hud-bamboo" }.Any(name =>
                    !File.Exists(Path.Combine(root, Shots, name + ".png"))))
                Skip = "需要多人竞速比赛实拍与竞速匹配模型。";
        }
    }
}
