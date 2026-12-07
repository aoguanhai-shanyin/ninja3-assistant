using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class RankModel : IBountyRankMatcher, IDisposable
{
    private const int Width = 110;
    private const int Height = 75;
    private readonly InferenceSession session;
    private readonly float[] pixels;
    private readonly float[] errors;
    private readonly OrtValue input;
    private readonly RunOptions runOptions = new();
    private readonly Mat floats = new();
    private FrameStamp? lastFrame;

    public string Backend { get; }

    private RankModel(InferenceSession session, string backend, int batchSize)
    {
        this.session = session;
        Backend = backend;
        pixels = new float[batchSize * Width * Height];
        errors = new float[batchSize];
        input = OrtValue.CreateTensorValueFromMemory<float>(pixels, [batchSize, 1, Height, Width]);
    }

    public static async Task<RankModel> Open(string path, bool useGpu, bool requireGpu, int batchSize = 1)
    {
        var (session, backend) = await WinMlSession.Open(path, useGpu, requireGpu);
        var model = new RankModel(session, backend, batchSize);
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

    public float Error(FrameStamp frame, Mat gray, int x, int y) =>
        Errors(frame, gray, [new(x, y)])[0];

    public unsafe ReadOnlySpan<float> Errors(FrameStamp frame, Mat gray, ReadOnlySpan<ScreenPoint> badges)
    {
        if (badges.Length != errors.Length)
            throw new ArgumentException("The number of badges must match the model batch size.", nameof(badges));
        if (lastFrame == frame)
            return errors;
        for (int i = 0; i < badges.Length; i++)
        {
            using var region = new Mat(gray, new Rect(badges[i].X, badges[i].Y, Width, Height));
            region.ConvertTo(floats, MatType.CV_32FC1, 1.0 / 255);
            new ReadOnlySpan<float>((void*)floats.Data, Width * Height).CopyTo(pixels.AsSpan(i * Width * Height));
        }
        Run();
        lastFrame = frame;
        return errors;
    }

    private void Run()
    {
        using var result = session.Run(runOptions, ["image"], [input], session.OutputNames);
        ReadOnlySpan<float> raw = result.First().GetTensorDataAsSpan<float>();
        if (raw.Length != errors.Length)
            throw new InvalidDataException("Unexpected S badge model output count.");
        for (int i = 0; i < errors.Length; i++)
            errors[i] = raw[i] / (74 * 45);
    }

    public void Dispose()
    {
        floats.Dispose();
        runOptions.Dispose();
        input.Dispose();
        session.Dispose();
    }
}
