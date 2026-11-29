using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace Ninja3Worker;

internal readonly record struct PlayerBody(float Left, float Top, float Right, float Bottom, float Confidence)
{
    public float Width => Right - Left;
    public float Height => Bottom - Top;
    private float CenterX => (Left + Right) / 2;
    private float CenterY => (Top + Bottom) / 2;

    public double Distance(PlayerBody other) =>
        double.Hypot(CenterX - other.CenterX, CenterY - other.CenterY);

    public float Overlap(PlayerBody other)
    {
        float width = Math.Max(0, Math.Min(Right, other.Right) - Math.Max(Left, other.Left));
        float height = Math.Max(0, Math.Min(Bottom, other.Bottom) - Math.Max(Top, other.Top));
        float intersection = width * height;
        return intersection / (Width * Height + other.Width * other.Height - intersection);
    }
}

internal sealed class HayabusaPlayer : IDisposable
{
    private readonly HayabusaObjectModel model;
    private readonly HayabusaHealthBar healthBar = new();
    private FrameStamp? lastFrame;
    private PlayerBody? current;
    private (FrameStamp Frame, PlayerBody Body)? previous;

    private HayabusaPlayer(HayabusaObjectModel model) => this.model = model;

    public string Backend => model.Backend;

    public static async Task<HayabusaPlayer> Open(string assets, bool offlineCpu) =>
        new(await HayabusaObjectModel.Open(assets, "hayabusa-player", ["player"], 70, 555, offlineCpu));

    public PlayerBody? Locate(FrameStamp frame, Mat image, bool rgba)
    {
        if (lastFrame == frame)
            return current;
        if (previous is { } seen)
        {
            double elapsed = Stopwatch.GetElapsedTime(seen.Frame.CapturedAt, frame.CapturedAt).TotalSeconds;
            if (frame.Generation != seen.Frame.Generation || elapsed is <= 0 or > .35)
                previous = null;
        }
        current = null;
        foreach (var detection in model.Detect(frame, image, rgba))
        {
            PlayerBody body = detection.Body;
            if (body.Left <= 0 || body.Top <= 70 || body.Right >= FrameLoop.Width ||
                body.Bottom >= 555 || body.Width < 12 || body.Height < 12)
                continue;
            if (previous is { } tracked &&
                body.Distance(tracked.Body) > Math.Min(240,
                    1600 * Stopwatch.GetElapsedTime(tracked.Frame.CapturedAt, frame.CapturedAt).TotalSeconds + 32))
                continue;
            if (current is not null)
            {
                current = null;
                break;
            }
            current = body;
        }
        if (current is { } found)
            previous = (frame, found);
        current = healthBar.Observe(frame, image, rgba, current);
        lastFrame = frame;
        return current;
    }

    public void Reset()
    {
        previous = null;
        lastFrame = null;
        current = null;
        healthBar.Reset();
        model.Reset();
    }

    public void Dispose()
    {
        healthBar.Dispose();
        model.Dispose();
    }
}

internal readonly record struct HayabusaObject(string Kind, PlayerBody Body);

internal sealed class HayabusaObjectModel : IDisposable
{
    private const int Size = 640;
    private const int PlaneLength = Size * Size;
    private const byte Letterbox = 114;
    private const float Normalize = 1F / 255;
    private readonly InferenceSession session;
    private readonly string[] inputName;
    private readonly float[] tensor = new float[3 * PlaneLength];
    private readonly OrtValue[] inputs;
    private readonly RunOptions run = new();
    private readonly Mat padded = new(Size, Size, MatType.CV_8UC3, Scalar.All(Letterbox));
    private readonly Mat converted = new();
    private readonly List<(PlayerBody Body, int Class, int Index)> candidates = [];
    private readonly List<HayabusaObject> accepted = [];
    private readonly HayabusaSlashVision? slashVision;
    private readonly HayabusaLightning? lightning;
    private readonly string[] classes;
    private readonly int cropTop;
    private readonly int cropBottom;
    private readonly int resizedHeight;
    private readonly int paddingTop;
    private readonly float confidence;
    private readonly float overlap;
    private FrameStamp? lastFrame;

    public string Backend { get; }

    private HayabusaObjectModel(InferenceSession session, string backend, string assets, string[] classes, int cropTop,
        int cropBottom, float confidence, float overlap)
    {
        this.session = session;
        Backend = backend;
        this.confidence = confidence;
        this.overlap = overlap;
        this.classes = classes;
        this.cropTop = cropTop;
        this.cropBottom = cropBottom;
        resizedHeight = (int)Math.Round((cropBottom - cropTop) / 2d);
        paddingTop = (int)Math.Round((Size - resizedHeight) / 2d - .1);
        try
        {
            if (classes.Contains("slash"))
            {
                slashVision = new();
                lightning = new(assets);
            }
            inputName = [session.InputMetadata.Single().Key];
            inputs = [OrtValue.CreateTensorValueFromMemory(tensor, [1, 3, Size, Size])];
        }
        catch
        {
            DisposeFrameBuffers();
            throw;
        }
    }

    public static async Task<HayabusaObjectModel> Open(string assets, string name, string[] classes,
        int cropTop, int cropBottom, bool offlineCpu)
    {
        string path = Path.Combine(assets, name + ".onnx");
        using var metadata = JsonDocument.Parse(File.ReadAllText(Path.ChangeExtension(path, ".json")));
        JsonElement spec = metadata.RootElement;
        int[] crop = spec.GetProperty("crop").EnumerateArray().Select(n => n.GetInt32()).ToArray();
        float confidence = spec.GetProperty("conf").GetSingle();
        float overlap = spec.GetProperty("iou").GetSingle();
        if (!spec.GetProperty("classes").EnumerateArray().Select(c => c.GetString()).SequenceEqual(classes) ||
            spec.GetProperty("imgsz").GetInt32() != Size ||
            !crop.SequenceEqual([0, cropTop, FrameLoop.Width, cropBottom]) ||
            !(confidence is > 0 and < 1) || !(overlap is > 0 and < 1))
            throw new InvalidOperationException($"{name} 的描述文件与运行参数不匹配。");

        using (var modelFile = File.OpenRead(path))
        {
            string hash = Convert.ToHexString(SHA256.HashData(modelFile));
            if (!hash.Equals(spec.GetProperty("onnx_sha256").GetString(), StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"{name} 的 SHA256 与描述文件不匹配。");
        }
        var (session, backend) = await WinMlSession.Open(path, useGpu: !offlineCpu, requireGpu: !offlineCpu);
        HayabusaObjectModel? model = null;
        try
        {
            NodeMetadata node = session.InputMetadata.Single().Value;
            if (node.ElementType != typeof(float) || !node.Dimensions.SequenceEqual([1, 3, Size, Size]))
                throw new InvalidOperationException($"{name} 需要固定的 640×640 RGB float32 输入。");
            model = new(session, backend, assets, classes, cropTop, cropBottom, confidence, overlap);
            model.Infer();
            // Both letterbox bands are immutable. Initialize once after the existing zero-input warmup.
            Array.Fill(model.tensor, Letterbox * Normalize);
            return model;
        }
        catch
        {
            if (model is null)
                session.Dispose();
            else
                model.Dispose();
            throw;
        }
    }

    public static Task<HayabusaObjectModel> OpenAttacks(string assets, bool offlineCpu) =>
        Open(assets, "hayabusa-detector", ["fire", "blackfire", "shuriken", "slash", "flash"], 90, 500, offlineCpu);

    public unsafe IReadOnlyList<HayabusaObject> Detect(FrameStamp frame, Mat image, bool rgba)
    {
        if (lastFrame == frame)
            return accepted;
        using var crop = new Mat(image, new Rect(0, cropTop, FrameLoop.Width, cropBottom - cropTop));
        using var target = new Mat(padded, new Rect(0, paddingTop, Size, resizedHeight));
        if (rgba)
        {
            Cv2.CvtColor(crop, converted, ColorConversionCodes.RGBA2BGR);
            Cv2.Resize(converted, target, target.Size());
        }
        else
        {
            Cv2.Resize(crop, target, target.Size());
        }

        var bgr = new ReadOnlySpan<byte>((void*)padded.Data, PlaneLength * 3);
        int first = paddingTop * Size;
        int end = first + resizedHeight * Size;
        for (int i = first, pixel = first * 3; i < end; i++, pixel += 3)
        {
            tensor[i] = bgr[pixel + 2] * Normalize;
            tensor[i + PlaneLength] = bgr[pixel + 1] * Normalize;
            tensor[i + PlaneLength * 2] = bgr[pixel] * Normalize;
        }
        Infer();
        slashVision?.AddTo(accepted, image, rgba);
        if (lightning?.Read(image, rgba) is { } charge) accepted.Add(charge);
        lastFrame = frame;
        return accepted;
    }

    public void Reset() => lastFrame = null;

    private void Infer()
    {
        using var results = session.Run(run, inputName, inputs, session.OutputNames);
        OrtValue output = results.Single();
        long[] shape = output.GetTensorTypeAndShape().Shape;
        if (shape.Length != 3 || shape[0] != 1 || shape[1] != 4 + classes.Length)
            throw new InvalidOperationException("隼白模型输出维度与类别数不一致。");

        ReadOnlySpan<float> data = output.GetTensorDataAsSpan<float>();
        int count = (int)shape[2];
        candidates.Clear();
        accepted.Clear();
        for (int i = 0; i < count; i++)
        {
            float score = data[4 * count + i];
            int kind = 0;
            bool valid = float.IsFinite(score);
            for (int j = 1; j < classes.Length; j++)
            {
                float candidate = data[(4 + j) * count + i];
                valid &= float.IsFinite(candidate);
                if (candidate > score)
                {
                    kind = j;
                    score = candidate;
                }
            }
            if (!valid || !(score >= confidence && score <= 1))
                continue;
            float x = data[i];
            float y = data[count + i];
            float w = data[2 * count + i];
            float h = data[3 * count + i];
            if (!float.IsFinite(x) || !float.IsFinite(y) || !float.IsFinite(w) || !float.IsFinite(h))
                continue;
            var body = new PlayerBody(
                Math.Clamp(2 * x - w, 0, FrameLoop.Width),
                Math.Clamp(2 * (y - paddingTop) - h + cropTop, cropTop, cropBottom),
                Math.Clamp(2 * x + w, 0, FrameLoop.Width),
                Math.Clamp(2 * (y - paddingTop) + h + cropTop, cropTop, cropBottom),
                score);
            if (body.Width > 0 && body.Height > 0)
                candidates.Add((body, kind, i));
        }
        candidates.Sort(static (a, b) => a.Body.Confidence == b.Body.Confidence
            ? a.Index.CompareTo(b.Index)
            : b.Body.Confidence.CompareTo(a.Body.Confidence));
        foreach (var candidate in candidates)
        {
            bool suppressed = false;
            foreach (HayabusaObject keep in accepted)
            {
                if (classes[candidate.Class] == keep.Kind && candidate.Body.Overlap(keep.Body) > overlap)
                {
                    suppressed = true;
                    break;
                }
            }
            if (!suppressed)
                accepted.Add(new(classes[candidate.Class], candidate.Body));
            if (classes.Length > 1 && accepted.Count == 300)
                break;
        }
    }

    public void Dispose()
    {
        DisposeFrameBuffers();
        inputs[0].Dispose();
        session.Dispose();
    }

    private void DisposeFrameBuffers()
    {
        slashVision?.Dispose();
        lightning?.Dispose();
        converted.Dispose();
        padded.Dispose();
        run.Dispose();
    }
}
