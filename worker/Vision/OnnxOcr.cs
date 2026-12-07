// SPDX-License-Identifier: Apache-2.0
// Portions Copyright (c) 2020 PaddlePaddle Authors. All Rights Reserved.
// PP-OCRv6 small pipeline ported from ok-oldking/OnnxOCR at 6e266b8 (Apache-2.0).
// Worker integration and CTC-based character positions are project modifications.
using Microsoft.ML.OnnxRuntime;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class OnnxOcr : IDisposable
{
    internal sealed record OcrText(string Text, OcrQueue.Word[] Words);
    private sealed record Crop(Mat Pixels, double[] Map, int WarpWidth, bool Rotated) : IDisposable
    {
        public void Dispose() => Pixels.Dispose();
    }
    private sealed record Token(int Index, int Start, int End, float Score);
    private readonly InferenceSession detector;
    private readonly InferenceSession recognizer;
    private readonly RunOptions run = new();
    private readonly string[] characters;
    private float[] tensorInput = [];
    private const int RecognitionHeight = 48;
    private const int RecognitionBatch = 6;

    private OnnxOcr(InferenceSession detector, InferenceSession recognizer, string[] characters)
    {
        this.detector = detector;
        this.recognizer = recognizer;
        this.characters = characters;
    }

    public static async Task<OnnxOcr> Open(string assets)
    {
        string directory = Path.Combine(assets, "ocr", "ppocrv6-small");
        string[] dictionary = File.ReadAllLines(Path.Combine(directory, "characters.txt"));
        if (dictionary.Length != 18_708)
            throw new InvalidDataException("PP-OCRv6 small 字典必须包含 18708 个字符。");
        string[] characters = ["", .. dictionary, " "];
        var (detector, _) = await WinMlSession.Open(Path.Combine(directory, "det.onnx"),
            useGpu: false, requireGpu: false, cpuThreads: 2).ConfigureAwait(false);
        InferenceSession? recognizer = null;
        try
        {
            (recognizer, _) = await WinMlSession.Open(Path.Combine(directory, "rec.onnx"),
                useGpu: false, requireGpu: false, cpuThreads: 2).ConfigureAwait(false);
            var ocr = new OnnxOcr(detector, recognizer, characters);
            try
            {
                ocr.Warmup();
                return ocr;
            }
            catch
            {
                ocr.run.Dispose();
                throw;
            }
        }
        catch
        {
            recognizer?.Dispose();
            detector.Dispose();
            throw;
        }
    }

    private void Warmup()
    {
        var pixels = Input(3 * 544 * 960);
        pixels.Span.Clear();
        using (var detInput = OrtValue.CreateTensorValueFromMemory<float>(OrtMemoryInfo.DefaultInstance, pixels, [1, 3, 544, 960]))
        using (detector.Run(run, detector.InputNames, [detInput], detector.OutputNames)) { }
        using var recInput = OrtValue.CreateTensorValueFromMemory<float>(OrtMemoryInfo.DefaultInstance, pixels[..(3 * RecognitionHeight * 320)],
            [1, 3, RecognitionHeight, 320]);
        using var recResult = recognizer.Run(run, recognizer.InputNames, [recInput], recognizer.OutputNames);
        var shape = recResult.First().GetTensorTypeAndShape();
        if (shape.Shape is not [1, > 0, 18_710])
            throw new InvalidDataException("PP-OCRv6 small 识别模型与字符字典不匹配。");
    }

    public unsafe OcrText Recognize(ReadOnlySpan<byte> bgra, int width, int height)
    {
        if (width <= 0 || height <= 0 || bgra.Length != checked(width * height * 4))
            throw new ArgumentException("OCR 输入必须为紧密排列的 BGRA 图像。", nameof(bgra));
        using var bgr = new Mat();
        fixed (byte* address = bgra)
        {
            using var source = Mat.FromPixelData(height, width, MatType.CV_8UC4, (nint)address);
            Cv2.CvtColor(source, bgr, ColorConversionCodes.BGRA2BGR);
        }
        Point2f[][] boxes = Detect(bgr);
        List<Crop> crops = [];
        try
        {
            foreach (var box in boxes)
                crops.Add(CreateCrop(bgr, box));
            string[] lines = new string[crops.Count];
            OcrQueue.Word[][] words = new OcrQueue.Word[crops.Count][];
            int[] indices = Enumerable.Range(0, crops.Count)
                .OrderBy(index => (double)crops[index].Pixels.Width / crops[index].Pixels.Height).ToArray();
            for (int start = 0; start < indices.Length; start += RecognitionBatch)
                RecognizeBatch(crops, indices.AsSpan(start, Math.Min(RecognitionBatch, indices.Length - start)),
                    lines, words, width, height);
            return new(string.Join('\n', lines.Where(text => !string.IsNullOrEmpty(text))),
                words.Where(value => value is not null).SelectMany(value => value).ToArray());
        }
        finally
        {
            foreach (var crop in crops) crop.Dispose();
        }
    }

    private unsafe Point2f[][] Detect(Mat bgr)
    {
        using var padded = new Mat();
        Mat source = bgr;
        if (bgr.Width + bgr.Height < 64)
        {
            Cv2.CopyMakeBorder(bgr, padded, 0, Math.Max(32, bgr.Height) - bgr.Height,
                0, Math.Max(32, bgr.Width) - bgr.Width, BorderTypes.Constant);
            source = padded;
        }
        double ratio = Math.Min(1, 960.0 / Math.Max(source.Width, source.Height));
        int width = Math.Max(32, (int)Math.Round((int)(source.Width * ratio) / 32.0) * 32);
        int height = Math.Max(32, (int)Math.Round((int)(source.Height * ratio) / 32.0) * 32);
        using var resized = new Mat();
        Cv2.Resize(source, resized, new(width, height));
        var pixels = Input(3 * height * width);
        Normalize(resized, width, pixels.Span, detection: true);
        using var input = OrtValue.CreateTensorValueFromMemory<float>(OrtMemoryInfo.DefaultInstance, pixels, [1, 3, height, width]);
        using var result = detector.Run(run, detector.InputNames, [input], detector.OutputNames);
        var shape = result.First().GetTensorTypeAndShape();
        long[] dimensions = shape.Shape;
        if (dimensions.Length != 4 || dimensions[0] != 1 || dimensions[1] != 1)
            throw new InvalidDataException("PP-OCRv6 small 检测模型输出格式不正确。");
        int mapHeight = checked((int)dimensions[2]), mapWidth = checked((int)dimensions[3]);
        using var heat = new Mat(mapHeight, mapWidth, MatType.CV_32FC1);
        result.First().GetTensorDataAsSpan<float>().CopyTo(new Span<float>((void*)heat.Data, mapHeight * mapWidth));
        using var binary = new Mat();
        Cv2.Compare(heat, .3, binary, CmpTypes.GT);
        Cv2.FindContours(binary, out Point[][] contours, out _, RetrievalModes.List, ContourApproximationModes.ApproxSimple);
        List<Point2f[]> boxes = [];
        foreach (var contour in contours.Take(1000))
        {
            var rectangle = Cv2.MinAreaRect(contour);
            if (Math.Min(rectangle.Size.Width, rectangle.Size.Height) < 3) continue;
            Point2f[] points = MiniBox(rectangle.Points());
            if (BoxScore(heat, points) < .5) continue;
            Point2f[] expanded = Expand(points, 1.6);
            rectangle = Cv2.MinAreaRect(expanded);
            if (Math.Min(rectangle.Size.Width, rectangle.Size.Height) < 5) continue;
            points = MiniBox(rectangle.Points());
            for (int i = 0; i < points.Length; i++)
                points[i] = new((float)Math.Clamp(Math.Round(points[i].X / mapWidth * source.Width), 0, bgr.Width - 1),
                    (float)Math.Clamp(Math.Round(points[i].Y / mapHeight * source.Height), 0, bgr.Height - 1));
            points = Clockwise(points);
            if ((int)Distance(points[0], points[1]) <= 3 || (int)Distance(points[0], points[3]) <= 3) continue;
            boxes.Add(points);
        }
        boxes = boxes.OrderBy(box => box[0].Y).ThenBy(box => box[0].X).ToList();
        for (int i = 0; i < boxes.Count - 1; i++)
            for (int j = i; j >= 0 && Math.Abs(boxes[j + 1][0].Y - boxes[j][0].Y) < 10 &&
                boxes[j + 1][0].X < boxes[j][0].X; j--)
                (boxes[j], boxes[j + 1]) = (boxes[j + 1], boxes[j]);
        return boxes.ToArray();
    }

    private static double BoxScore(Mat heat, Point2f[] box)
    {
        int left = Math.Clamp((int)Math.Floor(box.Min(point => point.X)), 0, heat.Width - 1);
        int right = Math.Clamp((int)Math.Ceiling(box.Max(point => point.X)), 0, heat.Width - 1);
        int top = Math.Clamp((int)Math.Floor(box.Min(point => point.Y)), 0, heat.Height - 1);
        int bottom = Math.Clamp((int)Math.Ceiling(box.Max(point => point.Y)), 0, heat.Height - 1);
        using var mask = Mat.Zeros(bottom - top + 1, right - left + 1, MatType.CV_8UC1).ToMat();
        Point[] polygon = box.Select(point => new Point((int)(point.X - left), (int)(point.Y - top))).ToArray();
        Cv2.FillPoly(mask, [polygon], Scalar.All(1));
        using var region = new Mat(heat, new Rect(left, top, mask.Width, mask.Height));
        return Cv2.Mean(region, mask).Val0;
    }

    private static Point2f[] MiniBox(Point2f[] points)
    {
        points = points.OrderBy(point => point.X).ToArray();
        bool left = points[1].Y > points[0].Y, right = points[3].Y > points[2].Y;
        return [points[left ? 0 : 1], points[right ? 2 : 3], points[right ? 3 : 2], points[left ? 1 : 0]];
    }

    private static Point2f[] Clockwise(Point2f[] points)
    {
        int first = Enumerable.Range(0, 4).MinBy(index => points[index].X + points[index].Y);
        int last = Enumerable.Range(0, 4).MaxBy(index => points[index].X + points[index].Y);
        var other = Enumerable.Range(0, 4).Where(index => index != first && index != last)
            .OrderBy(index => points[index].Y - points[index].X).ToArray();
        return [points[first], points[other[0]], points[last], points[other[1]]];
    }

    private static Point2f[] Expand(Point2f[] box, double ratio)
    {
        double area = Math.Abs(Cv2.ContourArea(box));
        double perimeter = Enumerable.Range(0, 4).Sum(i => Distance(box[i], box[(i + 1) % 4]));
        double distance = area * ratio / perimeter;
        // DB passes a rectangle to a rounded polygon offset. Integer vertices and
        // rounded joins retain its geometry without a separate Clipper runtime.
        Point2f[] vertices = box.Select(point => new Point2f((int)point.X, (int)point.Y)).ToArray();
        Point2d[] normals = new Point2d[4];
        for (int i = 0; i < 4; i++)
        {
            var a = vertices[i]; var b = vertices[(i + 1) % 4];
            double length = Distance(a, b);
            normals[i] = new((b.Y - a.Y) / length, (a.X - b.X) / length);
        }
        double step = 2 * Math.Acos(1 - Math.Min(.25, distance * .25) / distance);
        List<Point2f> expanded = [];
        for (int i = 0; i < 4; i++)
        {
            Point2d previous = normals[(i + 3) % 4], current = normals[i];
            double angle = Math.Atan2(previous.X * current.Y - previous.Y * current.X,
                previous.X * current.X + previous.Y * current.Y);
            int steps = Math.Max(1, (int)Math.Round(Math.Abs(angle) / step, MidpointRounding.AwayFromZero));
            double start = Math.Atan2(previous.Y, previous.X);
            for (int j = 0; j < steps; j++)
                Add(start + Math.Sign(angle) * step * j);
            Add(Math.Atan2(current.Y, current.X));
            void Add(double direction) => expanded.Add(new(
                (float)Math.Round(vertices[i].X + Math.Cos(direction) * distance, MidpointRounding.AwayFromZero),
                (float)Math.Round(vertices[i].Y + Math.Sin(direction) * distance, MidpointRounding.AwayFromZero)));
        }
        return expanded.ToArray();
    }

    private static Crop CreateCrop(Mat bgr, Point2f[] box)
    {
        int width = (int)Math.Max(Distance(box[0], box[1]), Distance(box[2], box[3]));
        int height = (int)Math.Max(Distance(box[0], box[3]), Distance(box[1], box[2]));
        Point2f[] target = [new(0, 0), new(width, 0), new(width, height), new(0, height)];
        using var forward = Cv2.GetPerspectiveTransform(box, target);
        using var inverse = Cv2.GetPerspectiveTransform(target, box);
        var pixels = new Mat();
        Cv2.WarpPerspective(bgr, pixels, forward, new(width, height), InterpolationFlags.Cubic, BorderTypes.Replicate);
        bool rotated = (double)height / width >= 1.5;
        if (rotated) Cv2.Rotate(pixels, pixels, RotateFlags.Rotate90Counterclockwise);
        double[] map = Enumerable.Range(0, 9).Select(index => inverse.At<double>(index / 3, index % 3)).ToArray();
        return new(pixels, map, width, rotated);
    }

    private void RecognizeBatch(List<Crop> crops, ReadOnlySpan<int> indices, string[] lines,
        OcrQueue.Word[][] words, int imageWidth, int imageHeight)
    {
        double maxRatio = 320.0 / RecognitionHeight;
        foreach (int index in indices)
            maxRatio = Math.Max(maxRatio, (double)crops[index].Pixels.Width / crops[index].Pixels.Height);
        int width = (int)(RecognitionHeight * maxRatio);
        int plane = RecognitionHeight * width;
        var pixels = Input(indices.Length * 3 * plane);
        int[] contentWidths = new int[indices.Length];
        for (int i = 0; i < indices.Length; i++)
        {
            Mat crop = crops[indices[i]].Pixels;
            int contentWidth = Math.Min(width, (int)Math.Ceiling(RecognitionHeight * (double)crop.Width / crop.Height));
            contentWidths[i] = contentWidth;
            using var resized = new Mat();
            Cv2.Resize(crop, resized, new(contentWidth, RecognitionHeight));
            Normalize(resized, width, pixels.Span.Slice(i * 3 * plane, 3 * plane), detection: false);
        }
        using var input = OrtValue.CreateTensorValueFromMemory<float>(OrtMemoryInfo.DefaultInstance,
            pixels, [indices.Length, 3, RecognitionHeight, width]);
        using var result = recognizer.Run(run, recognizer.InputNames, [input], recognizer.OutputNames);
        var shape = result.First().GetTensorTypeAndShape();
        if (shape.Shape is not [var count, var length, 18_710] || count != indices.Length)
            throw new InvalidDataException("PP-OCRv6 small 识别输出维度不正确。");
        ReadOnlySpan<float> scores = result.First().GetTensorDataAsSpan<float>();
        int steps = checked((int)length), classes = characters.Length;
        for (int i = 0; i < indices.Length; i++)
        {
            List<Token> tokens = [];
            int previous = -1;
            for (int step = 0; step < steps; step++)
            {
                ReadOnlySpan<float> row = scores.Slice((i * steps + step) * classes, classes);
                int best = 0;
                for (int candidate = 1; candidate < row.Length; candidate++)
                    if (row[candidate] > row[best]) best = candidate;
                if (best != 0 && best != previous)
                    tokens.Add(new(best, step, step + 1, row[best]));
                else if (best != 0)
                    tokens[^1] = tokens[^1] with { End = step + 1 };
                previous = best;
            }
            if (tokens.Count == 0 || tokens.Average(token => token.Score) < .5)
            {
                words[indices[i]] = [];
                continue;
            }
            lines[indices[i]] = string.Concat(tokens.Select(token => characters[token.Index]));
            Crop crop = crops[indices[i]];
            List<OcrQueue.Word> located = [];
            for (int t = 0; t < tokens.Count; t++)
            {
                // CTC emissions determine each boundary; gaps are shared at their
                // midpoint. Padding predictions have no image location and are omitted.
                double left = t == 0 ? 0 : (tokens[t - 1].End + tokens[t].Start) * .5;
                double right = t == tokens.Count - 1 ? steps : (tokens[t].End + tokens[t + 1].Start) * .5;
                left = Math.Clamp(left / steps * width / contentWidths[i] * crop.Pixels.Width, 0, crop.Pixels.Width);
                right = Math.Clamp(right / steps * width / contentWidths[i] * crop.Pixels.Width, 0, crop.Pixels.Width);
                if (right <= left) continue;
                Point2d[] corners = [Map(left, 0), Map(right, 0), Map(right, crop.Pixels.Height), Map(left, crop.Pixels.Height)];
                int x = Math.Clamp((int)Math.Floor(corners.Min(point => point.X)), 0, imageWidth - 1);
                int y = Math.Clamp((int)Math.Floor(corners.Min(point => point.Y)), 0, imageHeight - 1);
                int endX = Math.Clamp((int)Math.Ceiling(corners.Max(point => point.X)), x + 1, imageWidth);
                int endY = Math.Clamp((int)Math.Ceiling(corners.Max(point => point.Y)), y + 1, imageHeight);
                located.Add(new(characters[tokens[t].Index], x, y, endX - x, endY - y));
            }
            words[indices[i]] = located.ToArray();
            Point2d Map(double x, double y)
            {
                if (crop.Rotated) (x, y) = (crop.WarpWidth - y, x);
                double[] m = crop.Map;
                double denominator = m[6] * x + m[7] * y + m[8];
                return new((m[0] * x + m[1] * y + m[2]) / denominator,
                    (m[3] * x + m[4] * y + m[5]) / denominator);
            }
        }
    }

    private Memory<float> Input(int length)
    {
        // The OCR queue runs one inference at a time. Detection and recognition never overlap.
        if (tensorInput.Length < length) tensorInput = GC.AllocateUninitializedArray<float>(length);
        return tensorInput.AsMemory(0, length);
    }

    private static unsafe void Normalize(Mat bgr, int paddedWidth, Span<float> values, bool detection)
    {
        int width = bgr.Width, height = bgr.Height;
        if (width < paddedWidth) values.Clear();
        ReadOnlySpan<float> means = [.485f, .456f, .406f], deviations = [.229f, .224f, .225f];
        int plane = height * paddedWidth;
        for (int y = 0; y < height; y++)
        {
            byte* row = (byte*)bgr.Ptr(y);
            for (int x = 0; x < width; x++)
                for (int channel = 0; channel < 3; channel++)
                {
                    float value = row[x * 3 + channel] / 255f;
                    values[channel * plane + y * paddedWidth + x] = detection
                        ? (value - means[channel]) / deviations[channel] : (value - .5f) / .5f;
                }
        }
    }

    private static double Distance(Point2f a, Point2f b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    public void Dispose()
    {
        run.Dispose();
        recognizer.Dispose();
        detector.Dispose();
    }
}
