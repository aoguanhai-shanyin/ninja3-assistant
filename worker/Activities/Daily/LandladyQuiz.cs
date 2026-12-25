using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class LandladyQuiz(string assets, OcrQueue ocr, DailyProgress progress) : IActivity
{
    public static IActivity Create(string assets, OcrQueue ocr, DailyProgress progress) =>
        new LandladyQuiz(assets, ocr, progress);

    private static readonly Rect Header = new(90, 0, 340, 105);
    internal const string PageTitle = ArenaRewards.Landlady + "|[板极版]娘[问問向]答";
    private static readonly Rect QuizText = new(445, 112, 745, 458);
    private static readonly Rect Prompt = new(455, 115, 725, 167);
    private static readonly Rect Options = new(640, 335, 540, 228);
    private static int ColorOptionsTop => QuizText.Height + 18;
    private static readonly int[] Rows = [370, 450, 530];
    private readonly Rect[] optionStrip = new Rect[Rows.Length];
    private readonly GameScreenReader reader = new(assets, freeAttempts: true, arena: true);
    private readonly Mat rgba = new();
    private readonly Mat bgra = new();
    private readonly Mat evidence = new();
    private readonly Mat lastQuestion = new();
    private readonly Mat contrast = new();
    private readonly Mat difference = new();
    private readonly Dictionary<string, DailyProgress.QuizAnswer> bank = progress.ReadQuizAnswers();
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private GameScreen screen;
    public bool CanReceiveBountyInvite => screen.IsBountyInviteCheckpoint;
    private FrameStamp? request;
    private long generation;
    private long lastProgress;
    private long nextTap;
    private bool question;
    private bool? quizVisible;
    private bool returning;
    private bool unavailable;
    private bool rewardPending;
    private Task save = Task.CompletedTask;
    private (string Key, string[] Options, int Row)? pending;
    private string[]? rereadingOptions;
    private string? recordedQuestion;

    public Task Completion => completion.Task;
    public int CaptureRate => FrameLoop.MenuRate;
    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        question = White(new(425, 95, 790, 14)) && White(new(655, 322, 510, 13)) &&
            Fraction(new(660, 313, 510, 4), static p => p.Item0 < 35 && p.Item1 < 35 && p.Item2 < 35) > .95 &&
            Fraction(new(660, 580, 510, 4), static p => p.Item0 < 35 && p.Item1 < 35 && p.Item2 < 35) > .95;
        screen = question ? new(stamp, GameScene.LandladyQuiz) : reader.ReadUpright(stamp, rgba);
    }

    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (Completion.IsCompleted)
            return;
        long now = Qpc.Now;
        if (generation != stamp.Generation)
        {
            generation = stamp.Generation;
            request = null;
            lastProgress = now;
        }
        if (quizVisible != question)
        {
            quizVisible = question;
            touch.ChangeScene(stamp);
            return;
        }
        if (save.IsFaulted)
        {
            completion.TrySetException(save.Exception!.InnerExceptions);
            return;
        }
        if (now - lastProgress > Qpc.Milliseconds(40_000))
        {
            completion.TrySetException(new InvalidOperationException("未确认老板娘题目、选项或奖励。"));
            return;
        }
        if (question)
        {
            var feedback = ReadFeedback();
            if (feedback.Correct >= 0 || feedback.Wrong >= 0)
            {
                if (pending is { } answer && SameUnselectedRows(answer.Row) &&
                    (feedback.Correct == answer.Row && feedback.Wrong < 0 ||
                     feedback.Wrong == answer.Row && feedback.Correct < 0))
                {
                    bank.TryGetValue(answer.Key, out var known);
                    string selected = answer.Options[answer.Row];
                    string[] wrong = known?.Wrong ?? [];
                    string? correct = feedback.Correct == answer.Row ? selected :
                        feedback.Revealed >= 0 && feedback.Revealed != answer.Row ? answer.Options[feedback.Revealed] : known?.Correct;
                    if (feedback.Wrong == answer.Row)
                        wrong = wrong.Append(selected).Distinct(StringComparer.Ordinal).ToArray();
                    bank[answer.Key] = new(correct, wrong);
                    var snapshot = new Dictionary<string, DailyProgress.QuizAnswer>(bank);
                    save = save.ContinueWith(previous =>
                    {
                        previous.GetAwaiter().GetResult();
                        progress.SaveQuizAnswers(snapshot);
                    }, TaskScheduler.Default);
                    recordedQuestion = answer.Key;
                    pending = null;
                    lastProgress = now;
                }
                return;
            }
        }
        if (now < nextTap || !save.IsCompleted)
            return;
        if (returning && screen.Is(GameScene.Home))
        {
            if (unavailable)
                completion.TrySetException(new InvalidOperationException("老板娘问答没有可尝试的选项。"));
            else
                completion.TrySetResult();
            return;
        }
        if (!question && reader.ArenaSettlement(rgba) is { } settlement)
        {
            Tap(settlement);
            return;
        }
        if (!question && screen.Is(GameScene.Reward) && screen.ConfirmResult is { } reward && Tap(reward))
            return;
        if (!question && screen.Scene is GameScene.RankPreview or GameScene.RankTasks && screen.Back is { } back && Tap(back))
            return;

        var confirmed = ocr.TakeConfirmed(stamp, item => request == item.Frame);
        if (confirmed is not null || request is { } sent && ocr.RequestExpired(sent, now, 850))
            request = null;
        if (confirmed?.Error is { } error)
        {
            completion.TrySetException(error);
            return;
        }
        if (confirmed is not null)
        {
            Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
            if (question && confirmed.Region == "quiz-question")
            {
                if (Answer(confirmed.Words))
                    return;
            }
            else if (question && confirmed.Region == "quiz-body" && rereadingOptions is { } choices &&
                Same(evidence, Prompt, .35) && Same(evidence, Options, 3))
            {
                rereadingOptions = null;
                string body = Normalize(TextIn(confirmed.Words, new(0, 0, Prompt.Width * 2, Prompt.Height * 2)));
                if (body.Length >= 4 && Choose(body, choices))
                    return;
            }
            else if (!question && confirmed.Region == "quiz-navigation" && Navigate(confirmed.Words))
                return;
        }
        if (request is null)
        {
            rgba.CopyTo(evidence);
            if (question)
            {
                PrepareQuestionImage();
                ocr.Submit(stamp, "quiz-question", bgra);
            }
            else
            {
                Cv2.CvtColor(rgba, bgra, ColorConversionCodes.RGBA2BGRA);
                ocr.Submit(stamp, "quiz-navigation", bgra);
            }
            request = stamp;
        }

        bool Answer(OcrQueue.Word[] words)
        {
            if (returning || !Same(evidence, Prompt, .35) || !Same(evidence, Options, 3))
                return false;
            string text = TextIn(words, new(0, 0, QuizText.Width, 185));
            var prompt = Regex.Match(text, "^第(?:10|[0-9])?(?:/10)?[iI丨]?[问問向司][:：]?(.{4,})");
            string[] options = new string[3];
            for (int i = 0; i < options.Length; i++)
            {
                string label = ((char)('A' + i)).ToString();
                string pattern = $"^{label}(?:[.、:)·,]|(?=[\u3400-\u9fff]))(.+)$";
                var option = Regex.Match(TextIn(words, optionStrip[i]), pattern, RegexOptions.IgnoreCase);
                if (!option.Success)
                    option = Regex.Match(TextIn(words, new(645 - QuizText.X, Rows[i] - 33 - QuizText.Y, 534, 66)),
                        pattern, RegexOptions.IgnoreCase);
                if (!option.Success || (options[i] = Normalize(option.Groups[1].Value)).Length == 0)
                    return false;
            }
            if (prompt.Success)
                return Choose(Normalize(prompt.Groups[1].Value), options);

            // The counter is orange. Binarizing it can merge 问 and the colon into one misread glyph.
            // An explicit ordinal and three verified options let us reread only the original prompt in color.
            var prefix = OcrLabels.Find(words, "^第(?:10|[1-9])/10[\\u3400-\\u9fff][:：]?", new(0, 0, QuizText.Width, 185));
            if (prefix is not [var ordinal] || ordinal.Bounds.X > 50 || ordinal.Bounds.Right > 200)
                return false;
            using var body = new Mat(evidence, Prompt);
            Cv2.CvtColor(body, bgra, ColorConversionCodes.RGBA2BGRA);
            int top = Math.Max(0, ordinal.Bounds.Top + QuizText.Y - Prompt.Y - 8);
            int bottom = Math.Min(Prompt.Height, ordinal.Bounds.Bottom + QuizText.Y - Prompt.Y + 8);
            int right = ordinal.Bounds.Right + QuizText.X - Prompt.X;
            if (bottom <= top || right <= 0) return false;
            Cv2.Rectangle(bgra, new Rect(0, top, right, bottom - top), Scalar.White, -1);
            Cv2.CvtColor(bgra, contrast, ColorConversionCodes.BGRA2GRAY);
            Cv2.Threshold(contrast, contrast, 139, 255, ThresholdTypes.BinaryInv);
            var ink = Cv2.BoundingRect(contrast);
            if (ink.Width == 0) return false;
            const int margin = 15;
            var padding = new Rect(ink.X - margin, ink.Y - margin, ink.Width + 2 * margin, ink.Height + 2 * margin);
            using var glyphs = new Mat(bgra, padding.Intersect(new Rect(0, 0, Prompt.Width, Prompt.Height)));
            double scale = Math.Min(2, (double)FrameLoop.Width / glyphs.Width);
            Cv2.Resize(glyphs, bgra, default, scale, scale, InterpolationFlags.Cubic);
            rereadingOptions = options;
            ocr.Submit(stamp, "quiz-body", bgra);
            request = stamp;
            return true;
        }

        bool Choose(string prompt, string[] options)
        {
            int giftRow = GiftAnswer(prompt, options);
            if (giftRow < 0 && options.Distinct(StringComparer.Ordinal).Count() != options.Length)
                return false;
            string key = string.Join('\n', options.Order(StringComparer.Ordinal).Prepend(prompt));
            if (key == recordedQuestion)
                return false;
            if (pending is { } previous)
            {
                if (key == previous.Key || Same(lastQuestion, Options, 3))
                    return false;
                pending = null;
            }
            bank.TryGetValue(key, out var known);
            string? selected = known?.Correct ?? options.FirstOrDefault(option => known?.Wrong.Contains(option) != true);
            int row = giftRow >= 0 ? giftRow : Array.IndexOf(options, selected);
            if (row < 0)
            {
                if (!Tap(new(60, 50)))
                    return false;
                returning = unavailable = true;
                return true;
            }
            if (!Tap(new(910, Rows[row])))
                return false;
            pending = (key, options, row);
            rgba.CopyTo(lastQuestion);
            return true;
        }

        bool Navigate(OcrQueue.Word[] words)
        {
            bool quizPage = (White(new(425, 95, 790, 14)) || White(new(425, 212, 790, 16))) &&
                Find(PageTitle, Header) is not null;
            if (quizPage)
            {
                if (returning)
                    return Tap(new(60, 50));
                if (!rewardPending && Find("(?<!已)领取奖励", new(755, 380, 480, 150)) is { } claim && Tap(claim.Center))
                    return rewardPending = true;
                if (Find("今[天夭].*(?:已经?答完|全部答完)|明[天夭]再(?:来|答)|今日.*(?:已完成|已答完)|今日已领取",
                    new(435, 112, 765, 258), dark: true) is not null && Tap(new(60, 50)))
                    return returning = true;
                return Find("准备好了[吗嗎]?|继续答题|开始答题", new(755, 380, 480, 150)) is { } start && Tap(start.Center);
            }
            if (screen.Find(GameControl.OpenDuelArena) is { } arenaEntrance)
                return Tap(Find("[竞竟][技枝]场|决[斗鬥]场", new(970, 525, 310, 175))?.Center ?? arenaEntrance);
            if (Find(ArenaRewards.Landlady, new(995, 63, 155, 52)) is { } link &&
                Find("[竞竟]技商店", new(1150, 63, 130, 52)) is not null)
                return Tap(returning ? new(60, 50) : link.Center);
            if (Find("决[斗鬥]场", Header) is not null && Find("[竞竟][技枝]场", new(275, 105, 330, 145)) is { } menu)
                return Tap(returning ? new(75, 55) : menu.Center);
            if (reader.Match("daily-cleanup/duel-arena-menu") is not null)
                return Tap(returning ? new(75, 55) : new(430, 400));
            if (Find("奖杯结算", new(580, 208, 172, 67)) is not null)
                return Find("确定", new(535, 588, 220, 62)) is { } trophy && Tap(trophy.Center);
            return Find("上次成绩", new(210, 52, 150, 54)) is not null &&
                Find("确定", new(530, 632, 220, 67)) is { } history && Tap(history.Center);

            OcrLabels.Hit? Find(string pattern, Rect area, bool dark = false) =>
                OcrLabels.Find(words, pattern, area).FirstOrDefault(hit => Same(evidence, hit.Bounds, dark ? 4 : 6))
                    is { Bounds.Width: > 0 } hit ? hit : null;
        }

        bool Tap(ScreenPoint point)
        {
            if (!screen.TapAt(point, touch, holdMs: 70))
                return false;
            lastProgress = now;
            nextTap = now + Qpc.Milliseconds(650);
            return true;
        }
    }

    private void PrepareQuestionImage()
    {
        // Windows OCR can omit isolated one-character options. Present the original
        // three labels on a single line, retaining their bounds for independent parsing.
        Span<Rect> labels = stackalloc Rect[3];
        int x = 12;
        int top = ColorOptionsTop;
        int canvasWidth = QuizText.Width;
        for (int i = 0; i < Rows.Length; i++)
        {
            Rect row = new(650, Rows[i] - 24, 524, 48);
            using var pixels = new Mat(rgba, row);
            Cv2.CvtColor(pixels, contrast, ColorConversionCodes.RGBA2GRAY);
            Cv2.Threshold(contrast, contrast, 139, 255, ThresholdTypes.BinaryInv);
            var ink = Cv2.BoundingRect(contrast);
            int left = Math.Max(0, ink.Left - 3);
            int width = Math.Min(row.Width, ink.Right + 3) - left;
            labels[i] = new(row.X + left, row.Y, width, row.Height);
            if (x + width + 12 > FrameLoop.Width)
            {
                top += row.Height + 12;
                x = 12;
            }
            optionStrip[i] = new(x, top, width, row.Height);
            x += width + 12;
            canvasWidth = Math.Max(x, canvasWidth);
        }
        bgra.Create(top + 66, canvasWidth, MatType.CV_8UC4);
        bgra.SetTo(Scalar.White);
        using var question = new Mat(rgba, QuizText);
        using var binary = new Mat(bgra, new Rect(0, 0, QuizText.Width, QuizText.Height));
        Cv2.CvtColor(question, contrast, ColorConversionCodes.RGBA2GRAY);
        Cv2.Threshold(contrast, contrast, 150, 255, ThresholdTypes.Binary);
        Cv2.CvtColor(contrast, binary, ColorConversionCodes.GRAY2BGRA);
        for (int i = 0; i < Rows.Length; i++)
        {
            using var input = new Mat(rgba, labels[i]);
            using var output = new Mat(bgra, optionStrip[i]);
            Cv2.CvtColor(input, output, ColorConversionCodes.RGBA2BGRA);
        }
    }

    private static string TextIn(OcrQueue.Word[] words, Rect region) => OcrLabels.Compact(string.Concat(
        words.Where(word => region.Contains(new Point(word.Center.X, word.Center.Y))).Select(word => word.Text)));

    private static string Normalize(string text) => text.TrimEnd('。', '！', '？', '!', '?');

    private static int GiftAnswer(string prompt, string[] options)
    {
        // This tutorial question has two intentionally identical wrong answers.
        if (!prompt.Contains("这道题就送给你", StringComparison.Ordinal)) return -1;
        int correct = -1;
        for (int i = 0; i < options.Length; i++)
        {
            if (correct < 0 && Regex.IsMatch(options[i], "^正确答案[,，、]?请选我$")) correct = i;
            else if (!Regex.IsMatch(options[i], "^错误答案[,，、]?勿选$")) return -1;
        }
        return correct;
    }

    private bool Same(Mat before, Rect bounds, double tolerance)
    {
        using var source = new Mat(before, bounds);
        using var current = new Mat(rgba, bounds);
        Cv2.Absdiff(source, current, difference);
        var mean = Cv2.Mean(difference);
        return (mean.Val0 + mean.Val1 + mean.Val2) / 3 < tolerance;
    }

    // The result replaces the prompt and paints the selected row. The two
    // unchanged option labels tie the feedback to the question that was tapped.
    private bool SameUnselectedRows(int selected)
    {
        for (int i = 0; i < Rows.Length; i++)
            if (i != selected && !Same(lastQuestion, new(746, Rows[i] - 23, 350, 46), 3))
                return false;
        return true;
    }

    private bool White(Rect region) => Fraction(region, static p => p.Item0 > 225 && p.Item1 > 225 && p.Item2 > 225) > .90;

    private (int Correct, int Wrong, int Revealed) ReadFeedback()
    {
        int correct = -1, wrong = -1, revealed = -1;
        for (int i = 0; i < Rows.Length; i++)
        {
            Rect edge = new(1118, Rows[i] - 18, 24, 36);
            if (Fraction(edge, static p => p.Item1 >= 177 && p.Item1 - p.Item0 > 30 && p.Item1 - p.Item2 > 75) > .85)
                correct = i;
            if (Fraction(edge, static p => p.Item0 >= 220 && p.Item0 - p.Item1 > 100 && p.Item1 - p.Item2 > 40) > .85)
                wrong = i;
            if (Fraction(new(681, Rows[i] - 27, 60, 54), static p => p.Item1 - p.Item0 > 28 && p.Item1 - p.Item2 > 32) > .10)
                revealed = i;
        }
        return (correct, wrong, revealed);
    }

    private unsafe double Fraction(Rect region, Func<Vec4b, bool> matches)
    {
        int count = 0;
        for (int y = region.Y; y < region.Bottom; y++)
        {
            Vec4b* row = (Vec4b*)rgba.Ptr(y);
            for (int x = region.X; x < region.Right; x++)
                if (matches(row[x])) count++;
        }
        return count / (double)(region.Width * region.Height);
    }

    public void Dispose()
    {
        difference.Dispose();
        contrast.Dispose();
        lastQuestion.Dispose();
        evidence.Dispose();
        bgra.Dispose();
        rgba.Dispose();
        reader.Dispose();
        save.GetAwaiter().GetResult();
    }
}
