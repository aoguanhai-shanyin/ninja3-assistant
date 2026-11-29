using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace Ninja3Worker;

internal readonly record struct WeekendPeak(string Kind, Rect Bounds, float Confidence);
internal sealed record WeekendScores(IReadOnlySet<string> Markers, WeekendPeak[] Peaks)
{
    public bool Has(string marker) => Markers.Contains(marker);
    public int Count(string marker) => Peaks.Count(peak => peak.Kind == marker);
}

internal sealed class WeekendModel : IDisposable
{
    internal sealed record Region(int[] Box, int[] Size);
    internal sealed record Template(string Name, int[] Box, double Threshold, double Scale, bool Locate, int Height, int Width);
    internal sealed record Manifest(int Version, Region[] Regions, Template[] Templates);
    private readonly InferenceSession session;
    private readonly Template[] pages;
    private readonly Template[] sprites;
    private readonly Region[] regions;
    private readonly string[] names;
    private readonly float[][] buffers;
    private readonly OrtValue[] inputs;
    private readonly Mat gray = new();
    private readonly Mat normalized = new();
    private readonly Mat resized = new();
    private readonly RunOptions run = new();
    private FrameStamp? frame;
    private WeekendScores? current;

    public string Backend { get; }

    private WeekendModel(InferenceSession session, string backend, Manifest manifest)
    {
        this.session = session;
        Backend = backend;
        regions = manifest.Regions;
        pages = manifest.Templates.Where(template => !template.Locate).ToArray();
        sprites = manifest.Templates.Where(template => template.Locate).ToArray();
        names = regions.Select((_, i) => $"r{i}_roi").ToArray();
        buffers = regions.Select(region => new float[region.Size[0] * region.Size[1]]).ToArray();
        inputs = regions.Select((region, i) => OrtValue.CreateTensorValueFromMemory(buffers[i],
            [1, 1, region.Size[1], region.Size[0]])).ToArray();
    }

    public static async Task<WeekendModel> Open(string directory, bool offlineCpu)
    {
        string location = Path.Combine(directory, "weekend-matcher.json");
        var manifest = JsonSerializer.Deserialize(File.ReadAllText(location), WorkerDataJson.Default.Manifest)
            ?? throw new InvalidDataException("周末竞速模型缺少模板元数据。");
        if (manifest.Version != 1 || manifest.Regions.Length == 0 || manifest.Templates.Length == 0)
            throw new InvalidDataException("周末竞速模型元数据无法识别。");
        string path = Path.Combine(directory, "template-match.onnx");
        if (!offlineCpu)
        {
            try
            {
                return await OpenSession(useGpu: true);
            }
            catch (Exception error) when (error is OnnxRuntimeException or InvalidOperationException or
                System.Runtime.InteropServices.COMException)
            {
                Console.Error.WriteLine($"周末竞速模板模型使用 CPU，GPU 初始化失败：{error.Message}");
            }
        }
        return await OpenSession(useGpu: false);

        async Task<WeekendModel> OpenSession(bool useGpu)
        {
            var (session, backend) = await WinMlSession.Open(path, useGpu, requireGpu: useGpu, optimizeGraph: !useGpu);
            var model = new WeekendModel(session, backend, manifest);
            try
            {
                model.Run();
                return model;
            }
            catch
            {
                model.Dispose();
                throw;
            }
        }
    }

    public unsafe WeekendScores Read(FrameStamp stamp, Mat image, bool rgba)
    {
        if (frame == stamp && current is { } known)
            return known;
        if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height)
            throw new ArgumentException("竞速识别需要 1280×720 画面。", nameof(image));
        Cv2.CvtColor(image, gray, rgba ? ColorConversionCodes.RGBA2GRAY : ColorConversionCodes.BGR2GRAY);
        gray.ConvertTo(normalized, MatType.CV_32FC1, 1d / 255);
        for (int i = 0; i < regions.Length; i++)
        {
            Region region = regions[i];
            int width = region.Size[0], height = region.Size[1];
            using var source = new Mat(normalized, new Rect(region.Box[0], region.Box[1], region.Box[2], region.Box[3]));
            bool resize = source.Width != width || source.Height != height;
            if (resize)
                Cv2.Resize(source, resized, new(width, height), interpolation: InterpolationFlags.Area);
            Mat samples = resize ? resized : source;
            for (int row = 0; row < height; row++)
                new ReadOnlySpan<float>((void*)samples.Ptr(row), width).CopyTo(buffers[i].AsSpan(row * width, width));
        }
        current = Run();
        frame = stamp;
        return current;
    }

    private WeekendScores Run()
    {
        using var output = session.Run(run, names, inputs, session.OutputNames);
        using var values = output.GetEnumerator();
        if (!values.MoveNext())
            throw new InvalidDataException("周末竞速模型没有场景分数。");
        var pageScores = values.Current.GetTensorDataAsSpan<float>();
        if (pageScores.Length != pages.Length)
            throw new InvalidDataException("周末竞速模型的场景输出不匹配。");
        HashSet<string> markers = new(StringComparer.Ordinal);
        for (int i = 0; i < pages.Length; i++)
            if (pageScores[i] >= pages[i].Threshold)
                markers.Add(pages[i].Name);
        List<WeekendPeak> detected = [];
        foreach (var sprite in sprites)
        {
            if (!values.MoveNext())
                throw new InvalidDataException("周末竞速模型缺少定位输出。");
            long[] shape = values.Current.GetTensorTypeAndShape().Shape;
            int height = checked((int)shape[^2]), width = checked((int)shape[^1]);
            float[] scores = values.Current.GetTensorDataAsSpan<float>().ToArray();
            for (int i = 0; i < 6; i++)
            {
                int peak = -1;
                float maximum = (float)sprite.Threshold;
                for (int point = 0; point < scores.Length; point++)
                    if (scores[point] > maximum)
                    {
                        peak = point;
                        maximum = scores[point];
                    }
                if (peak < 0)
                    break;
                int x = peak % width, y = peak / width;
                var bounds = new Rect((int)Math.Round(sprite.Box[0] + x / sprite.Scale),
                    (int)Math.Round(sprite.Box[1] + y / sprite.Scale),
                    Math.Max(1, (int)Math.Round(sprite.Width / sprite.Scale)),
                    Math.Max(1, (int)Math.Round(sprite.Height / sprite.Scale)));
                detected.Add(new(sprite.Name, bounds, maximum));
                int left = Math.Max(0, x - 4), right = Math.Min(width, x + 5);
                for (int row = Math.Max(0, y - 4); row < Math.Min(height, y + 5); row++)
                    scores.AsSpan(row * width + left, right - left).Fill(-1);
            }
        }
        return new(markers, detected.ToArray());
    }

    public void Dispose()
    {
        gray.Dispose();
        normalized.Dispose();
        resized.Dispose();
        run.Dispose();
        foreach (OrtValue input in inputs)
            input.Dispose();
        session.Dispose();
    }
}
