using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;

namespace Ninja3Worker;

internal sealed record BossDodgeModelSpec(string Path, int ImageSize, float Confidence, string Sha256);
internal readonly record struct BossDodgeStep(int OffsetMs, HayabusaMove Action, int HoldMs);
internal sealed record BossFlashGeometry(double OffsetY, double HalfHeight, int ReferenceHeight);
internal sealed record BossDodgeMove(string Id, string Name, string OnsetClass, string StartSide,
    ImmutableArray<BossDodgeStep> Steps, BossFlashGeometry? FlashGeometry = null);
internal sealed record BossDodgeProfile(string BossId, string Name, BossDodgeModelSpec Model,
    ImmutableArray<BossDodgeMove> Moves)
{
    public static BossDodgeProfile Load(string path)
    {
        string fullPath = System.IO.Path.GetFullPath(path);
        return Parse(File.ReadAllText(fullPath), System.IO.Path.GetDirectoryName(fullPath)!, requireModelFile: true);
    }

    public static BossDodgeProfile Parse(string json, string baseDirectory, bool requireModelFile = false)
    {
        using var document = JsonDocument.Parse(json);
        JsonElement root = document.RootElement;
        if (Text(root, "schema") != "boss-dodge-profile-v1")
            throw new InvalidDataException("Boss 躲避配置 schema 必须为 boss-dodge-profile-v1。");
        string bossId = Text(root, "boss_id"), name = Text(root, "name");
        JsonElement model = root.GetProperty("model");
        string modelPath = Text(model, "path");
        if (modelPath.Contains("://", StringComparison.Ordinal) || modelPath.StartsWith(@"\\", StringComparison.Ordinal))
            throw new InvalidDataException("起手模型必须是本机 ONNX 文件。");
        modelPath = System.IO.Path.GetFullPath(modelPath, System.IO.Path.GetFullPath(baseDirectory));
        if (modelPath.StartsWith(@"\\", StringComparison.Ordinal) || modelPath.StartsWith("//", StringComparison.Ordinal))
            throw new InvalidDataException("起手模型必须是本机 ONNX 文件。");
        if (!System.IO.Path.GetExtension(modelPath).Equals(".onnx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("起手模型必须是 ONNX 文件。");
        int imageSize = Integer(model, "imgsz");
        if (imageSize is < 32 or > 4096 || imageSize % 32 != 0)
            throw new InvalidDataException("起手模型 imgsz 必须是 32 到 4096 的 32 倍数。");
        float confidence = model.GetProperty("confidence").GetSingle();
        if (!float.IsFinite(confidence) || confidence is <= 0 or > 1)
            throw new InvalidDataException("起手模型 confidence 必须大于 0 且不超过 1。");
        string sha256 = Text(model, "sha256");
        if (sha256.Length != 64 || !sha256.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("起手模型 sha256 必须是 64 位十六进制摘要。");
        if (requireModelFile)
        {
            using var file = File.OpenRead(modelPath);
            if (!Convert.ToHexString(SHA256.HashData(file)).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("起手模型 SHA256 与配置不一致。");
        }
        var moves = ImmutableArray.CreateBuilder<BossDodgeMove>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var classes = new HashSet<string>(StringComparer.Ordinal);
        foreach (JsonElement move in root.GetProperty("moves").EnumerateArray())
        {
            string id = Text(move, "id"), moveName = Text(move, "name"), onset = Text(move, "onset_class");
            if (onset is "boss" or "player" or "attack" or "fire" or "blackfire" or "shuriken" or "slash" or "flash")
                throw new InvalidDataException($"{onset} 是通用物体类别，不能用作具体招式起手。");
            if (!ids.Add(id) || !classes.Add(onset))
                throw new InvalidDataException("招式 id 和 onset_class 不得重复。");
            string side = Text(move, "start_side");
            if (side is not ("above" or "below" or "either"))
                throw new InvalidDataException("招式 start_side 必须为 above、below 或 either。");
            var steps = ImmutableArray.CreateBuilder<BossDodgeStep>();
            int previous = -1, reservedUntil = -1;
            foreach (JsonElement step in move.GetProperty("steps").EnumerateArray())
            {
                int offset = Integer(step, "offset_ms"), hold = Integer(step, "hold_ms");
                string actionName = Text(step, "action");
                if (!Enum.TryParse(actionName, ignoreCase: false, out HayabusaMove action) ||
                    action is not (HayabusaMove.Jump or HayabusaMove.FlipUp or HayabusaMove.FlipDown or
                        HayabusaMove.Drop or HayabusaMove.Roll or HayabusaMove.Wait or HayabusaMove.DodgeFlash))
                    throw new InvalidDataException($"运行时不支持动作 {actionName}；只接受移动动作、DodgeFlash 和 Wait。");
                if (offset is < 0 or > 60_000 || offset <= previous)
                    throw new InvalidDataException("躲避 offset_ms 必须在 0 到 60000 之间并严格递增。");
                if (hold is < 1 or > 500)
                    throw new InvalidDataException("运行时 hold_ms 必须在 1 到 500 之间。");
                if (action != HayabusaMove.Wait)
                {
                    if (offset < reservedUntil)
                        throw new InvalidDataException("相邻移动动作必须预留上次 hold_ms 和 35 毫秒按键窗口，不能重叠。");
                    reservedUntil = offset + hold + 35;
                }
                previous = offset;
                steps.Add(new(offset, action, hold));
            }
            if (!steps.Any(step => step.Action != HayabusaMove.Wait))
                throw new InvalidDataException($"招式 {id} 至少需要一个移动动作。");
            BossFlashGeometry? flashGeometry = null;
            if (move.TryGetProperty("flash_geometry", out var geometry))
            {
                if (geometry.ValueKind != JsonValueKind.Object || geometry.EnumerateObject().Any(property =>
                    property.Name is not ("offset_y" or "half_height" or "reference_height")))
                    throw new InvalidDataException("flash_geometry 只接受 offset_y、half_height 和 reference_height。");
                if (!geometry.TryGetProperty("reference_height", out var reference) || reference.ValueKind != JsonValueKind.Number ||
                    !reference.TryGetInt32(out int referenceHeight))
                    throw new InvalidDataException("flash_geometry reference_height 必须是正整数。");
                double offsetY = Number(geometry, "offset_y"), halfHeight = Number(geometry, "half_height");
                if (referenceHeight <= 0 || Math.Abs(offsetY) > referenceHeight || halfHeight <= 0 || halfHeight > referenceHeight)
                    throw new InvalidDataException("直线危险带参数必须在参考画面高度范围内，半高和参考高度必须大于零。");
                flashGeometry = new(offsetY, halfHeight, referenceHeight);
            }
            moves.Add(new(id, moveName, onset, side, steps.ToImmutable(), flashGeometry));
        }
        if (moves.Count == 0) throw new InvalidDataException("Boss 躲避配置至少需要一个招式。");
        return new(bossId, name, new(modelPath, imageSize, confidence, sha256.ToLowerInvariant()), moves.ToImmutable());
    }

    private static string Text(JsonElement element, string property)
    {
        string? value = element.GetProperty(property).GetString();
        return !string.IsNullOrWhiteSpace(value) ? value :
            throw new InvalidDataException($"Boss 躲避配置 {property} 不能为空。");
    }

    private static int Integer(JsonElement element, string property) => element.GetProperty(property).TryGetInt32(out int value)
        ? value : throw new InvalidDataException($"Boss 躲避配置 {property} 必须是整数。");

    private static double Number(JsonElement element, string property) => element.TryGetProperty(property, out var number) &&
        number.ValueKind == JsonValueKind.Number && number.TryGetDouble(out double value) && double.IsFinite(value)
        ? value : throw new InvalidDataException($"Boss 躲避配置 {property} 必须是有限数值。");
}
