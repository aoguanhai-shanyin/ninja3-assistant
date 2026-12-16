using OpenCvSharp;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaWeaponCountdownTests
{
    // Each row contains four unscaled, 128-pixel crops from the same training frame.
    private const string Fixture = "tests/fixtures/evidence/2026-12-10/hayabusa-185/round01-weapon-slots.png";
    private static readonly ScreenPoint[] Slots = [new(380, 628), new(522, 618), new(634, 618), new(900, 628)];

    [RetryScreens]
    [InlineData("fourth", 3, true, true)]
    [InlineData("fourth", 3, false, false)]
    [InlineData("first", 0, true, false)]
    public void RetriesOnlyAnUnchangedReadyButtonOnce(string name, int index, bool enabled, bool retry)
    {
        var reader = new HayabusaWeapons(readTrainingCountdown: true, requireBossBar: false) { RetryUnspent = enabled };
        var point = Slots[index];
        using var pixels = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        using var roi = new Mat(pixels, new Rect(point.X - 64, point.Y - 64, 128, 128));
        void Load(string state)
        {
            using var bgr = Cv2.ImRead(Path.Combine(RetryDirectory!, $"{name}-{state}.png"));
            Cv2.CvtColor(bgr, roi, ColorConversionCodes.BGR2RGBA);
        }
        long start = Qpc.Now;
        ScreenPoint? Observe(int ms) => reader.Observe(pixels, null, start + Qpc.Milliseconds(ms));
        Load("before");
        Assert.Null(Observe(0));
        Assert.Equal(point, Observe(100));
        reader.Accepted(point, Task.FromResult(true));
        Load("after");
        for (int ms = 200; ms <= 1000; ms += 100) Assert.Null(Observe(ms));
        Assert.Equal(retry ? point : null, Observe(1100));
        Assert.Equal(retry ? point : null, reader.RetryOffer);
        if (retry) reader.Accepted(point, Task.FromResult(true));
        for (int ms = 1200; ms <= 2800; ms += 100) Assert.Null(Observe(ms));
        if (index == 3)
        {
            Load("spent");
            for (int ms = 2900; ms <= 4000; ms += 100) Assert.Null(Observe(ms));
            Load("before");
            Assert.Null(Observe(4100));
            Assert.Equal(point, Observe(4200));
            Assert.Null(reader.RetryOffer);
        }
    }

    [LocalSlots]
    public void ReadsCooldownDigitsWithoutCountingChargesBadgesOrEmptySlotsAsCooldowns()
    {
        (string Frame, string Ready)[] cases = [
            ("52.06", "0000"),  // 20, 34, 20, 120
            ("94.08", "0100"),  // blue second slot, third slot outlined but still reads 10
            ("100.09", "0000"), // 7, 37, 4, 74
            ("134.11", "0000"), // 7, 3, empty, 40
            ("138.09", "0100"), // white second slot
            ("150.13", "1000"), // first slot has a small charge badge at bottom right
            ("170.09", "0000"), // relay panel, no combat controls
            ("178.09", "1001"), // both outer slots are ready
            ("32.03", "0000"),  // loading screen
            ("140.11", "0100"), // first slot reads 1, blue second slot
        ];
        using var sheet = Cv2.ImRead(Sheet!);
        using var rgba = sheet.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var frame = new Mat(720, 1280, MatType.CV_8UC4, Scalar.Black);
        List<string> failures = [];
        for (int row = 0; row < cases.Length; row++)
        {
            for (int col = 0; col < Slots.Length; col++)
            {
                var center = Slots[col];
                using var crop = new Mat(rgba, new Rect(128 * col, 128 * row, 128, 128));
                using var target = new Mat(frame, new Rect(center.X - 64, center.Y - 64, 128, 128));
                crop.CopyTo(target);
                bool ready = HayabusaWeapons.TrainingSlotReady(frame, center, large: col is 0 or 3);
                if (ready != (cases[row].Ready[col] == '1'))
                    failures.Add($"{cases[row].Frame}s slot {col + 1}: read ready={ready}");
            }
        }
        Assert.True(failures.Count == 0, string.Join(Environment.NewLine, failures));
    }

    private static string? Sheet
    {
        get
        {
            for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
            {
                string path = Path.Combine(directory.FullName, Fixture);
                if (File.Exists(path)) return path;
            }
            return null;
        }
    }

    private sealed class LocalSlotsAttribute : FactAttribute
    {
        public LocalSlotsAttribute()
        {
            if (Sheet is null) Skip = "需要 185 训练所的武器按钮回放。";
        }
    }

    private static string? RetryDirectory => Sheet is { } sheet ?
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(sheet)!, "../../2026-12-11/hayabusa-185/weapon-retry")) : null;

    private sealed class RetryScreensAttribute : TheoryAttribute
    {
        public RetryScreensAttribute()
        {
            if (RetryDirectory is not { } directory || !Directory.Exists(directory))
                Skip = "需要 185 武器冷却及层数变化实测截图。";
        }
    }
}
