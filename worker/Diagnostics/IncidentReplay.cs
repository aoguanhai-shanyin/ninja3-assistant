using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace Ninja3Worker;

// A case is self-contained. Replaying it cannot open a device, schedule input or update progress.
internal static class IncidentReplay
{
    internal sealed record Image(string Name, FrameStamp Stamp, byte[] Pixels);
    internal sealed record Observation(string Scene, ScreenPoint? Target);
    internal sealed record Comparison(string Name, string Expected, Observation Actual, bool Passed);
    internal sealed record Result(string Worker, string RecordedWorker, Comparison[] Frames, bool Passed);

    private static readonly string[] Names = ["before.png", "trigger.png", "after.png"];
    private const int ImageLimit = 5 * 1024 * 1024;

    internal static void Write(Stream output, string assets, string profile, object evidence, IEnumerable<Image> frames)
    {
        using var archive = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true);
        var expected = new List<object>();
        using var reader = TryOpenReader(assets, profile, out var readerError);
        foreach (var frame in frames)
        {
            byte[] png = WorkerScreenshot.EncodePng(frame.Pixels);
            using (var stream = archive.CreateEntry(frame.Name, CompressionLevel.NoCompression).Open())
                stream.Write(png);
            Observation? baseline = null;
            string? error = readerError;
            if (reader is not null)
            {
                try { baseline = Recognize(reader, assets, profile, png); }
                catch (Exception exception) { error = exception.GetType().Name; }
            }
            expected.Add(new { frame.Name, frame.Stamp, sha256 = Hash(png), baseline, error });
        }
        using var json = archive.CreateEntry("case.json").Open();
        json.Write(Encoding.UTF8.GetBytes(ProtocolJson.Serialize(new
        {
            format = 1, worker = ActivityPlugins.HostId.ToString(), profile, evidence, frames = expected
        })));
    }

    internal static Result Check(string file, string assets, string? expectedScene = null)
    {
        using var archive = ZipFile.OpenRead(file);
        using var document = JsonDocument.Parse(Read("case.json", 512 * 1024));
        var root = document.RootElement;
        var frames = root.GetProperty("frames");
        var profile = root.GetProperty("profile").GetString();
        if (root.GetProperty("format").GetInt32() != 1 || frames.GetArrayLength() is < 1 or > 3 ||
            profile is not ("navigation" or "warm-snow" or "warm-snow-multi" or "mail" or "family" or "shop" or "regional" or "bounty"))
            throw new InvalidDataException("回放文件格式不受支持。");
        using var reader = Reader(assets, profile);
        List<Comparison> results = [];
        var seen = new HashSet<string>();
        foreach (JsonElement frame in frames.EnumerateArray())
        {
            var name = frame.GetProperty("name").GetString()!;
            if (!Names.Contains(name) || !seen.Add(name)) throw new InvalidDataException("回放帧名称错误。");
            var png = Read(name, ImageLimit);
            if (frame.GetProperty("sha256").GetString() != Hash(png)) throw new InvalidDataException("回放帧校验失败。");
            var actual = Recognize(reader, assets, profile, png);
            var previous = frame.GetProperty("baseline");
            bool hasBaseline = previous.ValueKind == JsonValueKind.Object;
            string expected = hasBaseline ? previous.GetProperty("scene").GetString()! : "缺少识别基准";
            bool samePoint = hasBaseline && JsonElement.DeepEquals(previous.GetProperty("target"),
                ProtocolJson.ToElement(new { actual.Target }).GetProperty("target"));
            // An explicit correction is an independent assertion on the problem frame.
            bool correct = name == "trigger.png" && !string.IsNullOrWhiteSpace(expectedScene);
            if (correct) expected = expectedScene!;
            results.Add(new(name, expected, actual, actual.Scene == expected && (correct || samePoint)));
        }
        if (!seen.Contains("trigger.png")) throw new InvalidDataException("回放缺少触发帧。");
        return new(ActivityPlugins.HostId.ToString(), root.GetProperty("worker").GetString()!, [.. results],
            results.All(r => r.Passed));

        byte[] Read(string name, int limit)
        {
            var entry = archive.GetEntry(name) ?? throw new InvalidDataException("回放缺少文件。");
            if (entry.Length <= 0 || entry.Length > limit) throw new InvalidDataException("回放文件大小异常。");
            byte[] bytes = new byte[(int)entry.Length];
            using var source = entry.Open();
            source.ReadExactly(bytes);
            if (source.ReadByte() != -1) throw new InvalidDataException("回放文件大小不符。");
            return bytes;
        }
    }

    private static string Hash(byte[] bytes) => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes));

    // Keep original evidence even when a missing asset or a broken recognizer caused the failure.
    private static GameScreenReader? TryOpenReader(string assets, string profile, out string? error)
    {
        error = null;
        try { return Reader(assets, profile); }
        catch (Exception exception)
        {
            error = exception.GetType().Name;
            return null;
        }
    }

    internal static string Profile(string label)
    {
        if (label.Contains("雪落忍界", StringComparison.Ordinal))
            return label.Contains("多人", StringComparison.Ordinal) ? "warm-snow-multi" : "warm-snow";
        if (label.Contains("家族首领", StringComparison.Ordinal)) return "family";
        if (label.Contains("地区首领", StringComparison.Ordinal)) return "regional";
        if (label.Contains("邮件", StringComparison.Ordinal)) return "mail";
        if (label.Contains("商店", StringComparison.Ordinal)) return "shop";
        if (label.Contains("悬赏", StringComparison.Ordinal)) return "bounty";
        return "navigation";
    }

    private static GameScreenReader Reader(string assets, string profile) => profile switch
    {
        "warm-snow" or "warm-snow-multi" => new(assets, navigation: true, warmSnow: true),
        "shop" => new(assets, shops: true),
        "mail" => new(assets, navigation: true, freeAttempts: true, mailbox: true),
        "family" => new(assets, navigation: true, freeAttempts: true, dailyBounty: true, familyBossRoom: true),
        "bounty" or "regional" => new(assets, navigation: true, freeAttempts: true, bountyBoard: true, dailyBounty: true),
        _ => new(assets, navigation: true, monthly: true, freeAttempts: true, friends: true,
            limited: true, petPatrol: true, village: true, shops: true, arena: true, dailyBounty: true)
    };

    private static Observation Recognize(GameScreenReader reader, string assets, string profile, byte[] png)
    {
        if (png.Length < 24 || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) ||
            BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(16)) != FrameLoop.Width ||
            BinaryPrimitives.ReadUInt32BigEndian(png.AsSpan(20)) != FrameLoop.Height)
            throw new InvalidDataException("回放需要 1280×720 PNG。");
        using var bgr = Cv2.ImDecode(png, ImreadModes.Color);
        if (bgr.Empty()) throw new InvalidDataException("回放画面解码失败。");
        using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        if (profile is not ("warm-snow" or "warm-snow-multi"))
        {
            var stamp = new FrameStamp(1, 1, 0);
            if (reader.ReadFestivalGift(stamp, rgba) is { } festival)
                return new(festival.Scene.ToString(), festival.Entry ?? festival.Back);
            var scene = reader.ReadBgr(stamp, bgr);
            if (scene.Scene == GameScene.DefaultPreset) return new(scene.Scene.ToString(), null);
            if (profile == "mail" && MailboxRewards.Visible(rgba) && reader.Match("daily-cleanup/mail-title") is not null)
                return new("Mailbox", MailboxRewards.Close);
            if (profile == "family")
            {
                scene = reader.ReadFamilyBossPage(stamp, rgba) ?? scene;
                if (reader.ReadFamilyBossRoom(stamp, guest: true) is not null) return new("FamilyBossRoom", null);
            }
            if (profile == "regional")
            {
                using var watch = new RegionalWatch(assets);
                if (watch.Find(rgba) is { } join) return new("RegionalRecruitment", join);
            }
            if (profile is "bounty" or "regional") scene = reader.ReadDailyBounty(stamp, rgba);
            if (profile == "navigation" && reader.ArenaSettlement(rgba) is { } settlement)
                return new(nameof(GameScene.Settlement), settlement);
            if (profile == "navigation" && scene.Scene == GameScene.Unknown)
                scene = reader.ReadDailyMenuExit(stamp) ?? scene;
            return new(scene.Scene.ToString(), scene.Entry ?? scene.Back ?? scene.ConfirmResult ?? scene.BuyWithNinjaCoins);
        }
        if (profile == "warm-snow-multi")
        {
            var (screen, battle) = reader.ReadWarmSnowMultiplayer(rgba);
            return new(battle is null ? screen.Panel.ToString() : "Battle", screen.Action);
        }
        var (page, controls, run) = reader.ReadWarmSnowFrame(rgba, null, null, false, false, explore: true);
        if (page.Panel != WarmSnowPanel.Unknown) return new(page.Panel.ToString(), page.Next);
        if (controls is not null) return new("Battle", null);
        if (run.Stage == WarmSnowRunStage.SafeRoom) run = WarmSnowSafeRoom.Resolve(reader, rgba, run, true);
        return new(run.Stage.ToString(), run.Point);
    }
}
