using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class OcrReplay
{
    public static async Task<object> VerifyIdle(string repository, string assets)
    {
        const string fixture = "tests/fixtures/evidence/2026-11-29/daily-exploration/081653-nov29-152-family-boss-room.png";
        using var image = Cv2.ImRead(Path.Combine(repository, fixture));
        if (image.Empty()) throw new InvalidDataException("缺少 OCR 休眠回放画面。");
        using var pixels = image.CvtColor(ColorConversionCodes.BGR2BGRA);
        using var process = Process.GetCurrentProcess();
        var cold = Memory();
        await using var queue = new OcrQueue(assets, idleUnloadAfterMs: 1500);
        var initial = await Read(1);
        var warm = Memory();
        await WaitIdle(1);
        var idle = Memory();
        var timer = Stopwatch.StartNew();
        var rewarmed = await Read(5);
        timer.Stop();
        if (initial.Words.Length == 0 || !initial.Words.SequenceEqual(rewarmed.Words) || initial.Text != rewarmed.Text)
            throw new InvalidOperationException("OCR 会话释放后重新读同一画面的文字或坐标不一致。");
        await WaitIdle(2);
        return new { verified = true, fixture, cold, warm, idle, rewarmMs = timer.Elapsed.TotalMilliseconds,
            words = initial.Words.Length, engineUnloads = queue.EngineUnloads };

        object Memory()
        {
            process.Refresh();
            return new { workingMiB = process.WorkingSet64 / (double)(1 << 20),
                privateMiB = process.PrivateMemorySize64 / (double)(1 << 20) };
        }

        async Task WaitIdle(int count)
        {
            var wait = Stopwatch.StartNew();
            while (queue.EngineUnloads < count && wait.ElapsedMilliseconds < 6000) await Task.Delay(25);
            if (queue.EngineUnloads != count) throw new TimeoutException("OCR 未释放空闲会话。");
        }

        async Task<OcrQueue.Result> Read(long sequence)
        {
            var frame = new FrameStamp(sequence, 1, Qpc.Now);
            queue.Submit(frame, "verify-ocr-idle", pixels, new Rect(95, 12, 665, 119));
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 6000)
            {
                if (queue.TakeConfirmed(new(sequence + 1, 1, Qpc.Now), result => result.Frame == frame) is { } result)
                {
                    if (result.Error is not null) throw result.Error;
                    return result;
                }
                await Task.Delay(15);
            }
            throw new TimeoutException("OCR 没有返回当前帧结果。");
        }
    }

    // This local evidence set includes raw scenes and the small inputs that exposed
    // the earlier GPU detector failure. It never captures or controls the game.
    public static async Task<object> Verify(string repository, string assets)
    {
        string manifest = Path.Combine(repository, "tests/fixtures/experiments/2026-11-26/ocr-comparison/cases.json");
        if (!File.Exists(manifest))
            return new { verified = false, skipped = true, reason = "Local OCR regression evidence is unavailable." };

        using var document = JsonDocument.Parse(File.ReadAllText(manifest));
        using var engine = await OnnxOcr.Open(assets);
        List<object> cases = [];
        List<object> geometry = [];
        List<string> failures = [];
        int rawFields = 0, rawHits = 0, supplementaryFields = 0, supplementaryHits = 0;

        foreach (var item in document.RootElement.GetProperty("cases").EnumerateArray())
        {
            string id = item.GetProperty("id").GetString()!;
            string category = item.GetProperty("category").GetString()!;
            string file = Path.GetFullPath(Path.Combine(repository, item.GetProperty("image").GetString()!));
            string relative = Path.GetRelativePath(repository, file);
            // Resolve older local manifests against the relocated fixture tree.
            if (relative.StartsWith("data" + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                file = Path.Combine(repository, "tests", "fixtures", relative[5..]);
            using var source = Cv2.ImRead(file, ImreadModes.Color);
            if (source.Empty())
                throw new InvalidDataException($"OCR replay image is unavailable: {file}");
            Rect region = item.TryGetProperty("roi", out var crop) ? ReadRect(crop) : new(0, 0, source.Width, source.Height);
            using var input = new Mat(source, region);
            using var bgra = new Mat();
            Cv2.CvtColor(input, bgra, ColorConversionCodes.BGR2BGRA);
            byte[] bytes = GC.AllocateUninitializedArray<byte>(bgra.Width * bgra.Height * 4);
            Marshal.Copy(bgra.Data, bytes, 0, bytes.Length);
            var watch = Stopwatch.StartNew();
            var result = engine.Recognize(bytes, bgra.Width, bgra.Height);
            watch.Stop();
            bool raw = category is "quiz" or "food" or "house" or "shop" or "signin";
            List<object> fields = [];
            foreach (var expected in item.GetProperty("expected").EnumerateArray())
            {
                string text = expected.GetProperty("text").GetString()!;
                bool number = expected.GetProperty("kind").GetString() == "number";
                Rect area = ReadRect(expected.GetProperty("roi"));
                area.X -= region.X;
                area.Y -= region.Y;
                var words = result.Words.Where(word => area.Contains(new Point(word.Center.X, word.Center.Y))).ToArray();
                string actual = string.Concat(words.Select(word => word.Text));
                bool hit = Matches(text, actual, number);
                // Both of these inputs already missed with the original CPU
                // OnnxOCR pipeline. Report them without inventing a new accuracy goal.
                bool required = id != "food-seven-wide" && !(id == "daily-shop-stock" && number && text == "7");
                if (required && !hit)
                    failures.Add($"{id}: expected '{text}', read '{actual}' inside its annotated region.");
                if (raw) { rawFields++; if (hit) rawHits++; }
                else { supplementaryFields++; if (hit) supplementaryHits++; }
                fields.Add(new { expected = text, actual, required, hit, exact = Normalize(text) == Normalize(actual),
                    bounds = words.Select(word => new { word.X, word.Y, word.Width, word.Height }).ToArray() });
            }
            cases.Add(new { id, category, input = new { bgra.Width, bgra.Height }, elapsedMs = watch.Elapsed.TotalMilliseconds,
                text = result.Text, wordCount = result.Words.Length, fields });

            if (id == "house-fee-confirmation")
            {
                Rect prompt = new(460, 340, 370, 56);
                var amount = OcrLabels.Find(result.Words, @"(?<![0-9])5(?=饭团)", prompt);
                var food = OcrLabels.Find(result.Words, "饭团", prompt);
                var training = OcrLabels.Find(result.Words, "继续进行修炼", prompt);
                var button = OcrLabels.Find(result.Words, "确定", new(700, 475, 220, 100));
                bool distinct = amount.Length == 1 && food.Length == 1 && training.Length == 1 && button.Length == 1 &&
                    amount[0].Bounds != food[0].Bounds && amount[0].Bounds != training[0].Bounds &&
                    amount[0].Bounds.X < food[0].Bounds.X && food[0].Bounds.X < training[0].Bounds.X &&
                    amount[0].Bounds.Intersect(new Rect(574, 356, 20, 30)).Width > 0;
                Require(distinct, "House fee, food, continuation text and confirmation must retain distinct glyph locations.");
                geometry.Add(new { id, distinct, amount = amount.Select(hit => Box(hit.Bounds)).ToArray(),
                    food = food.Select(hit => Box(hit.Bounds)).ToArray(), training = training.Select(hit => Box(hit.Bounds)).ToArray(),
                    confirm = button.Select(hit => Box(hit.Bounds)).ToArray() });
            }
            if (id == "monthly-eleven")
            {
                int[] days = [11, 12, 15];
                Rect[] columns = [new(320, 456, 80, 43), new(520, 456, 80, 43), new(1120, 456, 80, 43)];
                var dates = days.Select((day, index) => OcrLabels.Find(result.Words, $"第{day}天", columns[index])).ToArray();
                bool separated = dates.All(hits => hits.Length == 1) &&
                    dates[0][0].Center.X < dates[1][0].Center.X && dates[1][0].Center.X < dates[2][0].Center.X;
                Require(separated, "Monthly sign-in days 11, 12 and 15 must remain in their individual calendar columns.");
                geometry.Add(new { id, separated, dates = dates.Select(hits => hits.Select(hit => Box(hit.Bounds)).ToArray()).ToArray() });
            }
        }
        Require(rawFields == 34 && supplementaryFields == 17, "The OCR replay must cover all 20 cases and 51 annotated fields.");
        return new { verified = failures.Count == 0, cases = cases.Count, raw = new { fields = rawFields, hits = rawHits },
            supplementary = new { fields = supplementaryFields, hits = supplementaryHits },
            geometry, failures, results = cases,
            note = "Private diagnostic evidence, not a production accuracy estimate. Shared-source crops are supplementary. " +
                "Archived CPU misses (wide 7 and the raw shop price 7) are reported; other fields and individual repeated-digit locations are required. " +
                "Production policy actions still require verify-house, verify-quiz, verify-monthly and activity settlement replays." };

        void Require(bool condition, string message)
        {
            if (!condition) failures.Add(message);
        }
    }

    private static Rect ReadRect(JsonElement value) => new(value[0].GetInt32(), value[1].GetInt32(),
        value[2].GetInt32(), value[3].GetInt32());

    private static object Box(Rect value) => new { value.X, value.Y, value.Width, value.Height };

    private static bool Matches(string expected, string actual, bool number)
    {
        string target = Normalize(expected), value = Normalize(actual);
        return number ? Regex.IsMatch(value, @"(?<![0-9])" + Regex.Escape(target) + @"(?![0-9])") :
            value.Contains(target, StringComparison.Ordinal);
    }

    private static string Normalize(string value) => string.Concat(value.Normalize(NormalizationForm.FormKC)
        .Where(character => !char.IsWhiteSpace(character) && (!char.IsPunctuation(character) || character == '/')))
        .ToLowerInvariant();
}
