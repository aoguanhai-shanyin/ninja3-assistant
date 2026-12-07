using System.Globalization;
using System.Text;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace Ninja3Worker;

internal readonly record struct BossOnsetDetection(string MoveId, float Confidence, PlayerBody Body);

// A separate full-frame, end-to-end onset model; the existing attack model is unchanged.
internal sealed class BossOnsetModel : IDisposable
{
    private readonly InferenceSession session;
    private readonly string[] inputNames;
    private readonly OrtValue[] inputs;
    private readonly RunOptions run = new();
    private readonly Mat padded, converted = new();
    private readonly float[] tensor;
    private readonly Dictionary<int, string> moveIds;
    private readonly List<BossOnsetDetection> detections = [];
    private readonly int size, plane, resizedHeight, paddingTop;
    private readonly float confidence, scale;
    private FrameStamp? lastFrame;

    private BossOnsetModel(InferenceSession session, string backend, BossDodgeProfile profile,
        Dictionary<int, string> moveIds)
    {
        this.session = session;
        Backend = backend;
        this.moveIds = moveIds;
        size = profile.Model.ImageSize;
        confidence = profile.Model.Confidence;
        plane = size * size;
        tensor = new float[plane * 3];
        Array.Fill(tensor, 114f / 255);
        scale = (float)size / FrameLoop.Width;
        resizedHeight = (int)Math.Round(FrameLoop.Height * (double)size / FrameLoop.Width);
        paddingTop = (int)Math.Round((size - resizedHeight) / 2d - .1);
        padded = new(size, size, MatType.CV_8UC3, Scalar.All(114));
        inputNames = [session.InputMetadata.Single().Key];
        try
        {
            inputs = [OrtValue.CreateTensorValueFromMemory(tensor, [1, 3, size, size])];
        }
        catch
        {
            padded.Dispose();
            converted.Dispose();
            run.Dispose();
            throw;
        }
    }

    public string Backend { get; }

    public static async Task<BossOnsetModel> Open(BossDodgeProfile profile, bool offlineCpu,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var (session, backend) = await WinMlSession.Open(profile.Model.Path, useGpu: !offlineCpu, requireGpu: !offlineCpu);
        BossOnsetModel? model = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (session.InputMetadata.Count != 1 || session.OutputMetadata.Count != 1)
                throw new InvalidDataException("起手模型需要一个 RGB 输入和一个 end-to-end 输出。");
            NodeMetadata input = session.InputMetadata.Single().Value;
            NodeMetadata output = session.OutputMetadata.Single().Value;
            int size = profile.Model.ImageSize;
            if (input.ElementType != typeof(float) || !input.Dimensions.SequenceEqual([1, 3, size, size]) ||
                output.ElementType != typeof(float) || !output.Dimensions.SequenceEqual([1, 300, 6]))
                throw new InvalidDataException("起手模型必须使用配置尺寸的 [1,3,imgsz,imgsz] float32 输入和 [1,300,6] end-to-end 输出。");
            if (!session.ModelMetadata.CustomMetadataMap.TryGetValue("names", out string? names))
                throw new InvalidDataException("起手模型缺少 names 元数据，不能猜测类别编号。");
            Dictionary<int, string> labels = ParseNames(names);
            var moveIds = new Dictionary<int, string>();
            foreach (BossDodgeMove move in profile.Moves)
            {
                int[] matches = labels.Where(pair => pair.Value == move.OnsetClass).Select(pair => pair.Key).ToArray();
                if (matches.Length != 1)
                    throw new InvalidDataException($"起手类别 {move.OnsetClass} 必须在 ONNX names 中精确出现一次。");
                moveIds.Add(matches[0], move.Id);
            }
            model = new(session, backend, profile, moveIds);
            model.Infer(); // Prewarm before FrameLoop starts.
            cancellationToken.ThrowIfCancellationRequested();
            return model;
        }
        catch
        {
            if (model is null) session.Dispose();
            else model.Dispose();
            throw;
        }
    }

    public unsafe IReadOnlyList<BossOnsetDetection> Read(FrameStamp frame, Mat rgba)
    {
        if (lastFrame == frame) return detections;
        if (rgba.Size() != new Size(FrameLoop.Width, FrameLoop.Height) || rgba.Type() != MatType.CV_8UC4)
            throw new InvalidDataException("起手检测需要 1280×720 RGBA 画面。");
        Cv2.CvtColor(rgba, converted, ColorConversionCodes.RGBA2BGR);
        using var target = new Mat(padded, new Rect(0, paddingTop, size, resizedHeight));
        Cv2.Resize(converted, target, target.Size());
        var bgr = new ReadOnlySpan<byte>((void*)padded.Data, plane * 3);
        int first = paddingTop * size, end = first + resizedHeight * size;
        for (int i = first, pixel = first * 3; i < end; i++, pixel += 3)
        {
            tensor[i] = bgr[pixel + 2] / 255f;
            tensor[i + plane] = bgr[pixel + 1] / 255f;
            tensor[i + plane * 2] = bgr[pixel] / 255f;
        }
        Infer();
        lastFrame = frame;
        return detections;
    }

    private void Infer()
    {
        using var results = session.Run(run, inputNames, inputs, session.OutputNames);
        OrtValue output = results.Single();
        if (!output.GetTensorTypeAndShape().Shape.SequenceEqual([1L, 300L, 6L]))
            throw new InvalidDataException("起手模型输出必须是 [1,300,6]。");
        ReadOnlySpan<float> values = output.GetTensorDataAsSpan<float>();
        detections.Clear();
        for (int row = 0; row < 300; row++)
        {
            ReadOnlySpan<float> box = values.Slice(row * 6, 6);
            bool finite = true;
            foreach (float value in box) finite &= float.IsFinite(value);
            if (!finite || box[4] < confidence || box[4] > 1 || box[5] < 0 || box[5] != MathF.Truncate(box[5]) ||
                box[5] > int.MaxValue || !moveIds.TryGetValue((int)box[5], out string? moveId)) continue;
            var body = new PlayerBody(Math.Clamp(box[0] / scale, 0, FrameLoop.Width),
                Math.Clamp((box[1] - paddingTop) / scale, 0, FrameLoop.Height),
                Math.Clamp(box[2] / scale, 0, FrameLoop.Width),
                Math.Clamp((box[3] - paddingTop) / scale, 0, FrameLoop.Height), box[4]);
            if (body.Width > 0 && body.Height > 0) detections.Add(new(moveId, box[4], body));
        }
        detections.Sort(static (a, b) => b.Confidence.CompareTo(a.Confidence));
    }

    internal static Dictionary<int, string> ParseNames(string names)
    {
        // Ultralytics stores a Python dictionary literal; some exporters use JSON.
        try
        {
            using var document = JsonDocument.Parse(names);
            if (document.RootElement.ValueKind == JsonValueKind.Object)
            {
                var labels = new Dictionary<int, string>();
                foreach (JsonProperty property in document.RootElement.EnumerateObject())
                    Add(labels, int.Parse(property.Name, CultureInfo.InvariantCulture), property.Value.GetString()!);
                if (labels.Count == 0) throw new InvalidDataException("ONNX names 不能为空。");
                return labels;
            }
        }
        catch (JsonException) { }
        int cursor = 0;
        var result = new Dictionary<int, string>();
        Skip();
        Expect('{');
        Skip();
        while (cursor < names.Length && names[cursor] != '}')
        {
            int begin = cursor;
            while (cursor < names.Length && char.IsAsciiDigit(names[cursor])) cursor++;
            if (begin == cursor || !int.TryParse(names.AsSpan(begin, cursor - begin), CultureInfo.InvariantCulture, out int id))
                throw new InvalidDataException("ONNX names 类别编号无效。");
            Skip();
            Expect(':');
            Skip();
            if (cursor >= names.Length || names[cursor] is not ('\'' or '"'))
                throw new InvalidDataException("ONNX names 类别名称需要引号。");
            char quote = names[cursor++];
            var label = new StringBuilder();
            bool closed = false;
            while (cursor < names.Length)
            {
                char value = names[cursor++];
                if (value == quote) { closed = true; break; }
                if (value == '\\')
                {
                    if (cursor >= names.Length) break;
                    char escaped = names[cursor++];
                    value = escaped switch
                    {
                        '\\' => '\\', '\'' => '\'', '"' => '"', 'n' => '\n', 'r' => '\r', 't' => '\t',
                        _ => throw new InvalidDataException("ONNX names 包含不支持的转义。")
                    };
                }
                label.Append(value);
            }
            if (!closed) throw new InvalidDataException("ONNX names 类别名称未闭合。");
            Add(result, id, label.ToString());
            Skip();
            if (cursor < names.Length && names[cursor] == ',') { cursor++; Skip(); }
            else if (cursor >= names.Length || names[cursor] != '}')
                throw new InvalidDataException("ONNX names 类别之间缺少逗号。");
        }
        Expect('}');
        Skip();
        if (cursor != names.Length || result.Count == 0) throw new InvalidDataException("ONNX names 格式无效。");
        return result;

        void Skip() { while (cursor < names.Length && char.IsWhiteSpace(names[cursor])) cursor++; }
        void Expect(char value)
        {
            if (cursor >= names.Length || names[cursor++] != value)
                throw new InvalidDataException("ONNX names 格式无效。");
        }
        static void Add(Dictionary<int, string> labels, int id, string label)
        {
            if (id < 0 || string.IsNullOrWhiteSpace(label) || !labels.TryAdd(id, label))
                throw new InvalidDataException("ONNX names 类别编号或名称无效。");
        }
    }

    public void Dispose()
    {
        inputs[0].Dispose();
        padded.Dispose();
        converted.Dispose();
        run.Dispose();
        session.Dispose();
    }
}
