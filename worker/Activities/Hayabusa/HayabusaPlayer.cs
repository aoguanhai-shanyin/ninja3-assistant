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
    private readonly HayabusaAppearance appearance = new();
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
        var priorBody = current;
        current = null;
        foreach (var detection in model.Detect(frame, image, rgba))
        {
            PlayerBody body = detection.Body;
            if (body.Left <= 0 || body.Top <= 70 || body.Right >= FrameLoop.Width ||
                body.Bottom >= 555 || body.Width < 12 || body.Height < 12 || IsStatusIcon(image, rgba, body))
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
        {
            previous = (frame, found);
            appearance.Remember(frame, image, rgba, found);
        }
        current = healthBar.Observe(frame, image, rgba, current);
        if (current is null && previous is { } recent)
            current = HayabusaHealthBar.FromHitFlash(image, rgba, priorBody ?? recent.Body);
        current ??= appearance.Find(frame, image, rgba);
        lastFrame = frame;
        return current;
    }

    internal static unsafe bool IsStatusIcon(Mat image, bool rgba, PlayerBody body)
    {
        if (body.Width is >= 38 and <= 62 && body.Height is >= 54 and <= 84 &&
            Math.Abs((body.Left + body.Right) / 2 - 463) <= 6 && Math.Abs((body.Top + body.Bottom) / 2 - 130) <= 8)
            return IsBossCooldown(image, rgba);
        if (body.Width is < 30 or > 51 || body.Height is < 42 or > 60 ||
            Math.Abs((body.Left + body.Right) / 2 - 233) > 6 || Math.Abs((body.Top + body.Bottom) / 2 - 150) > 6)
            return false;
        // Check all six blue spokes of the snowflake and the gaps in the live status icon.
        return Blue(233, 135) && Blue(233, 128) && Blue(233, 142) && Blue(226, 131) && Blue(240, 138) &&
            Blue(240, 131) && Blue(226, 138) && !Blue(226, 135) && !Blue(240, 135) && !Blue(229, 140) && !Blue(237, 140);

        bool Blue(int x, int y)
        {
            byte* pixel = (byte*)image.Ptr(y) + x * (rgba ? 4 : 3);
            int red = pixel[rgba ? 0 : 2], blue = pixel[rgba ? 2 : 0];
            return blue > 170 && blue - red > 85 && pixel[1] - red > 40;
        }
    }

    private static unsafe bool IsBossCooldown(Mat image, bool rgba)
    {
        // Every cooldown occupies two separate lines: an isolated status glyph and its pale timer.
        return Count(451, 105, 464, 126) >= 35 && Count(465, 105, 478, 126) >= 45 &&
            Count(444, 107, 450, 127) + Count(482, 107, 488, 127) <= 8 && Count(450, 133, 479, 138) <= 6 &&
            Count(450, 141, 464, 155, pale: true) >= 30 && Count(466, 140, 479, 155, pale: true) >= 30 &&
            Count(448, 157, 480, 161) <= 10;

        int Count(int left, int top, int right, int bottom, bool pale = false)
        {
            int result = 0, stride = rgba ? 4 : 3;
            for (int y = top; y <= bottom; y++)
            {
                byte* pixel = (byte*)image.Ptr(y) + left * stride;
                for (int x = left; x <= right; x++, pixel += stride)
                {
                    int r = pixel[rgba ? 0 : 2], g = pixel[1], b = pixel[rgba ? 2 : 0];
                    int min = Math.Min(r, Math.Min(g, b)), max = Math.Max(r, Math.Max(g, b));
                    bool match = pale ? min > 114 && max - min < 83 : max > 155 && r + g + b - min - max > 103;
                    if (match) result++;
                }
            }
            return result;
        }
    }

    public void Reset()
    {
        previous = null;
        lastFrame = null;
        current = null;
        healthBar.Reset();
        appearance.Reset();
        model.Reset();
    }

    public void Dispose()
    {
        healthBar.Dispose();
        appearance.Dispose();
        model.Dispose();
    }
}

internal readonly record struct HayabusaObject(string Kind, PlayerBody Body, bool HeldLightning = false);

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
    private readonly Mat resizedRgba = new();
    private readonly Mat lastImage = new();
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
        // MuMu may return the identical rendered image at several capture timestamps.
        // Reuse only pixel detections. Motion and input deadlines still use the new timestamp.
        if (lastFrame?.Generation == frame.Generation && image.IsContinuous() &&
            lastImage.Type() == image.Type() && lastImage.Size() == image.Size())
        {
            int bytes = checked((int)(image.Total() * image.ElemSize()));
            if (new ReadOnlySpan<byte>((void*)image.Data, bytes).SequenceEqual(new ReadOnlySpan<byte>((void*)lastImage.Data, bytes)))
            {
                lastFrame = frame;
                return accepted;
            }
        }
        using var crop = new Mat(image, new Rect(0, cropTop, FrameLoop.Width, cropBottom - cropTop));
        using var target = new Mat(padded, new Rect(0, paddingTop, Size, resizedHeight));
        if (rgba)
        {
            Cv2.Resize(crop, resizedRgba, target.Size());
            Cv2.CvtColor(resizedRgba, target, ColorConversionCodes.RGBA2BGR);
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
        image.CopyTo(lastImage);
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
        resizedRgba.Dispose();
        lastImage.Dispose();
        padded.Dispose();
        run.Dispose();
    }
}
