using System.Text.Json;
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace Ninja3Worker;

internal enum IntelligenceCardArea { Board, Shop }

internal readonly record struct CardPortrait(IntelligenceCardArea Area, int Slot, string Card, float Score,
    float Margin, string UpperCard, float UpperScore, float UpperMargin);

internal sealed class IntelligencePortraits : IDisposable
{
    internal static readonly Rect[] Slots =
    [
        new(67, 138, 145, 172), new(237, 138, 145, 172), new(407, 138, 145, 172),
        new(67, 325, 145, 172), new(237, 325, 145, 172), new(407, 325, 145, 172),
        new(67, 512, 145, 172), new(237, 512, 145, 172), new(407, 512, 145, 172),
        new(645, 196, 167, 199), new(836, 196, 167, 199), new(1027, 196, 167, 199),
        new(645, 403, 167, 199), new(836, 403, 167, 199)
    ];
    private const int SearchHeight = 85;
    private const int SearchWidth = 130;
    private const int Plane = SearchHeight * SearchWidth;
    private readonly InferenceSession session;
    private readonly OrtValue[] inputs;
    private readonly RunOptions run = new();
    private readonly float[] pixels = new float[14 * 3 * Plane];
    private readonly Mat resized = new();
    private readonly Mat rgb = new();
    private readonly Mat details = new();
    private readonly Mat detailGray = new();
    private readonly Mat correlation = new();
    private readonly string[] catalog;
    private FrameStamp? last;
    private CardPortrait[] portraits = [];

    public string Backend { get; }

    private IntelligencePortraits(InferenceSession session, string backend, string[] catalog)
    {
        this.session = session;
        Backend = backend;
        this.catalog = catalog;
        inputs = [OrtValue.CreateTensorValueFromMemory(pixels, [14, 3, SearchHeight, SearchWidth])];
    }

    public static async Task<IntelligencePortraits> Open(string directory, bool offlineCpu)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(directory, "intelligence-cards.json")));
        string[] cards = catalog.RootElement.GetProperty("cards").EnumerateArray().Select(card =>
            card.GetProperty("id").GetString() ?? throw new InvalidDataException("情报模拟战卡牌 ID 缺失。")).ToArray();
        if (cards.Length < 2 || cards.Distinct(StringComparer.Ordinal).Count() != cards.Length)
            throw new InvalidDataException("情报模拟战卡牌目录无效。");
        var (session, backend) = await WinMlSession.Open(Path.Combine(directory, "intelligence-portrait-batch.onnx"),
            useGpu: !offlineCpu, requireGpu: !offlineCpu);
        var model = new IntelligencePortraits(session, backend, cards);
        try
        {
            using var sheet = Cv2.ImRead(Path.Combine(directory, "intelligence-card-details.png"));
            if (sheet.Size() != new Size(110, cards.Length * 86))
                throw new InvalidDataException("情报模拟战卡名与头像校验图不完整。");
            Cv2.CvtColor(sheet, model.details, ColorConversionCodes.BGR2RGB);
            Cv2.CvtColor(sheet, model.detailGray, ColorConversionCodes.BGR2GRAY);
            model.Run();
            return model;
        }
        catch
        {
            model.Dispose();
            throw;
        }
    }

    public IntelligenceSlot Classify(int slot, Mat image, bool rgba, bool selected)
    {
        var candidate = portraits[slot];
        if (candidate.Score >= (selected ? .87f : .88f) && candidate.Margin >= .15f)
            return new(CardSlotState.Known, candidate.Card);
        using var cell = new Mat(image, Slots[slot]);
        Cv2.Resize(cell, resized, new(150, 181), interpolation: InterpolationFlags.Area);
        Cv2.CvtColor(resized, rgb, rgba ? ColorConversionCodes.RGBA2RGB : ColorConversionCodes.BGR2RGB);
        int predicted = Array.IndexOf(catalog, candidate.Card);
        using var printed = new Mat(rgb, new Rect(20, 144, 125, 37));
        double name = NameScore(printed, predicted);
        if (selected && candidate.Score >= .85f && candidate.Margin >= .15f && name >= .9 ||
            candidate.UpperCard == candidate.Card && candidate.UpperScore >= .89f && candidate.UpperMargin >= .25f && name >= .86)
            return new(CardSlotState.Known, candidate.Card);

        using var caption = new Mat(rgb, new Rect(0, 138, 150, 43));
        int best = -1;
        double maximum = -1, second = -1;
        for (int i = 0; i < catalog.Length; i++)
        {
            double score = NameScore(caption, i);
            if (score > maximum)
            {
                second = maximum;
                maximum = score;
                best = i;
            }
            else
                second = Math.Max(second, score);
        }
        bool named = maximum >= .75 && maximum - second >= (maximum >= .84 ? .06 : .12);
        bool glowing = maximum >= .65 && maximum - second >= .1 && best == predicted &&
            candidate.Score >= .8f && candidate.Margin >= .2f;
        if (!named && !glowing)
            return new(CardSlotState.Unknown);

        using var upper = new Mat(rgb, new Rect(0, 25, 135, 100));
        using var gray = new Mat();
        Cv2.CvtColor(upper, gray, ColorConversionCodes.RGB2GRAY);
        List<(double Score, Point Offset)> corners = [];
        foreach (var (x, y) in new[] { (0, 0), (80, 0), (0, 45), (80, 45) })
        {
            using var patch = new Mat(detailGray, new Rect(x, best * 86 + y, 30, 20));
            Cv2.MatchTemplate(gray, patch, correlation, TemplateMatchModes.CCoeffNormed);
            Cv2.MinMaxLoc(correlation, out _, out double score, out _, out Point at);
            corners.Add((score, new(at.X - x, at.Y - y)));
        }
        bool Aligned(int minimum, double threshold) => corners.Any(a => a.Score >= threshold &&
            corners.Count(b => b.Score >= threshold && Math.Abs(a.Offset.X - b.Offset.X) <= 4 &&
                Math.Abs(a.Offset.Y - b.Offset.Y) <= 4) >= minimum);
        return named && Aligned(2, .8) || glowing && Aligned(3, .83)
            ? new(CardSlotState.Known, catalog[best]) : new(CardSlotState.Unknown);
    }

    private double NameScore(Mat caption, int card)
    {
        using var name = new Mat(details, new Rect(0, 86 * card + 65, 105, 21));
        Cv2.MatchTemplate(caption, name, correlation, TemplateMatchModes.CCoeffNormed);
        Cv2.MinMaxLoc(correlation, out _, out double score, out _, out _);
        return score;
    }

    public unsafe IReadOnlyList<CardPortrait> MatchBoardAndShop(FrameStamp frame, Mat image, bool rgba)
    {
        if (last == frame)
            return portraits;
        if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height)
            throw new ArgumentException("情报模拟战卡牌匹配需要 1280×720 画面。", nameof(image));
        for (int slot = 0; slot < Slots.Length; slot++)
        {
            using var face = new Mat(image, Slots[slot]);
            Cv2.Resize(face, resized, new(150, 181), interpolation: InterpolationFlags.Area);
            Cv2.CvtColor(resized, rgb, rgba ? ColorConversionCodes.RGBA2RGB : ColorConversionCodes.BGR2RGB);
            int offset = slot * 3 * Plane;
            for (int y = 0; y < SearchHeight; y++)
            {
                Vec3b* row = (Vec3b*)rgb.Ptr(30 + y);
                int start = offset + y * SearchWidth;
                for (int x = 0; x < SearchWidth; x++)
                {
                    Vec3b p = row[x];
                    pixels[start + x] = p.Item0;
                    pixels[start + Plane + x] = p.Item1;
                    pixels[start + 2 * Plane + x] = p.Item2;
                }
            }
        }
        Run();
        last = frame;
        return portraits;
    }

    private void Run()
    {
        using var result = session.Run(run, ["images"], inputs, ["scores", "upper_scores"]);
        ReadOnlySpan<float> scores = result.First().GetTensorDataAsSpan<float>();
        ReadOnlySpan<float> upper = result.Last().GetTensorDataAsSpan<float>();
        if (scores.Length != Slots.Length * catalog.Length || upper.Length != scores.Length)
            throw new InvalidDataException("情报模拟战模型输出与卡牌目录不匹配。");
        var matches = new CardPortrait[Slots.Length];
        for (int slot = 0; slot < Slots.Length; slot++)
        {
            int start = slot * catalog.Length;
            var full = Best(scores.Slice(start, catalog.Length));
            var top = Best(upper.Slice(start, catalog.Length));
            matches[slot] = new(slot < 9 ? IntelligenceCardArea.Board : IntelligenceCardArea.Shop,
                slot < 9 ? slot : slot - 9, catalog[full.Index], full.Score, full.Margin, catalog[top.Index], top.Score, top.Margin);
        }
        portraits = matches;
    }

    private static (int Index, float Score, float Margin) Best(ReadOnlySpan<float> values)
    {
        int index = 0;
        float best = float.NegativeInfinity, second = float.NegativeInfinity;
        for (int i = 0; i < values.Length; i++)
        {
            float score = values[i];
            if (!float.IsFinite(score))
                throw new InvalidDataException("情报模拟战模型返回无效分数。");
            if (score >= best)
            {
                index = i;
                second = best;
                best = score;
            }
            else if (score > second)
                second = score;
        }
        return (index, best, best - second);
    }

    public void Dispose()
    {
        correlation.Dispose();
        detailGray.Dispose();
        details.Dispose();
        rgb.Dispose();
        resized.Dispose();
        inputs[0].Dispose();
        run.Dispose();
        session.Dispose();
    }
}
