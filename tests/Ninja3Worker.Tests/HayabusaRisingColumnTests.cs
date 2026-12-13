using System.Text.Json;
using Xunit;

namespace Ninja3Worker;

public sealed class HayabusaRisingColumnTests
{
    [Theory]
    [InlineData(true, false, false, HayabusaMove.Wait)]
    [InlineData(false, true, true, HayabusaMove.FlipUp)]
    [InlineData(false, true, false, null)]
    [InlineData(false, false, false, null)]
    public void PreparationRequiresMatchingPlayerAndControl(bool grounded, bool below, bool up, object? expected)
    {
        var screen = new GameScreen(default, GameScene.Battle, DodgeControls: new(up),
            PlayerPosition: new(380, below ? 435 : 365, 400, !below && !grounded, grounded));
        Assert.Equal(expected, new HayabusaRisingCue(true).Preparation(screen));
        Assert.Equal(grounded && !below && !up, HayabusaRisingCue.Ready(screen));
    }

    [RecordedColumn]
    public void TeacherAndLiveWaveAgreeAndOtherFormsStayInactive()
    {
        using var data = JsonDocument.Parse(File.ReadAllText(Fixture!));
        foreach (var clip in data.RootElement.EnumerateObject())
        foreach (bool mirrored in new[] { false, true })
        {
            var reader = new HayabusaRisingColumn();
            List<(int Frame, HayabusaRisingCue Cue)> starts = [];
            bool prepared = false;
            foreach (var observation in clip.Value.EnumerateArray())
            {
                int frame = observation.GetProperty("frame").GetInt32();
                int rope = observation.GetProperty("rope").GetInt32();
                double ms = observation.GetProperty("ms").GetDouble();
                var attacks = observation.GetProperty("stars").EnumerateArray().Select(p =>
                {
                    float x = Position(p[0].GetInt32()), y = p[1].GetInt32();
                    return new HayabusaObject("shuriken", new(x - 14, y - 14, x + 14, y + 14, .8f));
                }).ToArray();
                float px = Position(380);
                var s = new GameScreen(new(frame, 1, Qpc.Milliseconds((int)Math.Round(1000 + ms))), GameScene.Battle,
                    Player: new(px - 20, rope - 49, px + 20, rope - 1, .8f), Attacks: attacks, RopeHeight: rope);
                var result = reader.Read(s);
                prepared |= result.Prepare;
                if (result.FirstJumpAt != 0) starts.Add((frame, result));
            }
            if (clip.Name is "teacher3" or "max04")
            {
                Assert.True(prepared, clip.Name);
                Assert.True(starts.Count == 1, $"{clip.Name} starts {starts.Count}");
                var (seen, cue) = starts.Single();
                double predicted = (cue.FirstJumpAt - Qpc.Milliseconds(1000)) * 1000.0 / System.Diagnostics.Stopwatch.Frequency;
                double expected = clip.Name == "teacher3" ? (4075 - 4010) / 30.0 * 1000 : 2090;
                Assert.True(Math.Abs(predicted - expected) <= 110, $"{clip.Name} at {seen}: {predicted:F0} vs {expected:F0}");
                Assert.InRange(cue.TimeScale, clip.Name == "teacher3" ? .97 : .90, clip.Name == "teacher3" ? 1.03 : 1.15);
            }
            else Assert.True(!prepared && starts.Count == 0, $"{clip.Name} prepared {prepared}, starts {starts.Count}");
            int Position(int x) => mirrored ? 1280 - x : x;
        }
    }

    private static string? Fixture
    {
        get
        {
            for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
            {
                string path = Path.Combine(dir.FullName, "tests/fixtures/evidence/2026-12-10/hayabusa-185/shuriken-three-replay.json");
                if (File.Exists(path)) return path;
            }
            return null;
        }
    }

    private sealed class RecordedColumnAttribute : FactAttribute
    {
        public RecordedColumnAttribute()
        {
            if (Fixture is null) Skip = "需要 185 实机和原作者教学片段的手里剑检测记录。";
        }
    }
}
