using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class BountySquadMemory
{
    public int? Squad { get; set; }
    public void Forget() => Squad = null;
}

// Owns OCR while the squad deployment menu is open. A selected preview is not
// an equipped squad: 一键上阵 must accompany its 使用中 badge or a fresh equip-success toast.
internal sealed class BountySquadSelection(int squad, OcrQueue ocr, Action<string>? status = null,
    BountySquadMemory? memory = null, string activity = "悬赏", bool fromHome = false) : IDisposable
{
    private enum Stage { Open, List, Preview, Equip, Return }
    internal static readonly Rect EquipQuestion = new(200, 330, 900, 85);
    internal static readonly Rect EquipCancelLabel = new(350, 490, 230, 80);
    internal const string EquipQuestionPattern = "是否将.{1,40}装备为当前方案";
    private static readonly Rect Grid = new(280, 162, 712, 347);
    private readonly BountySquadMemory remembered = memory ?? new();
    private readonly Mat current = new(), evidence = new();
    private FrameStamp frame;
    private FrameStamp? request;
    private Stage stage;
    private long started, nextAction, generation;
    private string? name;
    private Task<bool>? equipConfirmation;
    private FrameStamp? equipPrompt;
    private int revealAttempts;
    private bool setupVisible;
    public bool Enabled => squad != 0;
    public bool Active { get; private set; }
    public bool Confirmed => remembered.Squad == squad;
    public bool ListVisible => !current.Empty() && IsList(current, rgba: false);

    public void Observe(FrameStamp stamp, Mat rgba)
    {
        if (!Enabled || Confirmed && !Active) return;
        frame = stamp;
        setupVisible = IsSetup(rgba);
        Cv2.CvtColor(rgba, current, ColorConversionCodes.RGBA2BGRA);
    }

    public void Begin()
    {
        if (!Enabled || Confirmed || Active) return;
        Active = true;
        stage = Stage.Open;
        started = Qpc.Now;
        nextAction = 0;
        request = null;
        name = null;
        equipConfirmation = null;
        equipPrompt = null;
        revealAttempts = 0;
    }

    public void Reset()
    {
        Active = false;
        request = null;
    }

    public bool Update(GameScreen screen, TouchLoop touch)
    {
        if (!Active) return false;
        if (screen.Scene is GameScene.Battle or GameScene.Settlement or GameScene.BountyDefeat)
        {
            Active = false;
            request = null;
            status?.Invoke($"本次{activity}在小队 {squad} 切换确认前已开战，未将切换记为成功。");
            return false;
        }
        if (frame.Generation != generation)
        {
            generation = frame.Generation;
            request = null;
            started = Qpc.Now;
        }
        long now = Qpc.Now;
        if (now - started > Qpc.Milliseconds(45_000))
            throw new InvalidOperationException($"未确认{activity}小队 {squad} 已启用（阶段 {stage}，小队页 {setupVisible}，方案列表 {ListVisible}）。");
        if (now < nextAction || equipConfirmation is { IsCompleted: false }) return true;
        if (equipPrompt is { } prompt)
        {
            // A missed down can reuse the confirmed prompt once. Any pixel or
            // scene change requires a fresh OCR result before tapping again.
            equipPrompt = null;
            if (stage == Stage.Equip && CanRepeatEquip(prompt, frame, equipConfirmation, evidence, current) && ConfirmEquip())
                return true;
        }
        bool equipPressed = equipConfirmation is { IsCompletedSuccessfully: true, Result: true };
        if (stage == Stage.Return)
        {
            if (!screen.Is(fromHome ? GameScene.Home : GameScene.TeamRoom)) return true;
            remembered.Squad = squad;
            Active = false;
            status?.Invoke(equipPressed
                ? $"{activity}已切换至小队 {squad}（{name}）。" :
                $"{activity}当前已是小队 {squad}（{name}），无需切换。");
            return true;
        }
        if (fromHome && stage == Stage.Open && screen.Is(GameScene.Home))
        {
            if (screen.Find(GameControl.OpenSquad) is { } entrance) Tap(entrance);
            return true;
        }
        if (ListVisible)
        {
            if (!equipPressed) ChooseFromList();
            return true;
        }
        // The setup page can omit 默认模式选择. Once the fixed controls confirm the
        // page, use the same evidence as orphan-page recovery instead of waiting for OCR.
        if (setupVisible && stage is Stage.Open or Stage.List)
        {
            if (Tap(new(360, 680))) stage = Stage.List;
            return true;
        }
        var result = ocr.TakeConfirmed(frame, item => item.Frame == request && item.Region == "bounty-squad");
        if (result is not null)
        {
            request = null;
            if (result.Error is not null) throw new InvalidOperationException($"读取{activity}小队失败。", result.Error);
            Act(result.Words);
        }
        if (request is { } sent && ocr.RequestExpired(sent, now, 1200)) request = null;
        if (request is null && now >= nextAction)
        {
            current.CopyTo(evidence);
            ocr.Submit(frame, "bounty-squad", current);
            request = frame;
        }
        return true;

        bool ConfirmEquip()
        {
            var pressed = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!Tap(new(810, 530), pressed)) return false;
            remembered.Forget();
            equipConfirmation = pressed.Task;
            // Read the short result toast promptly. Only an undelivered tap may be retried.
            nextAction = now + Qpc.Milliseconds(100);
            return true;
        }

        void Act(OcrQueue.Word[] words)
        {
            OcrLabels.Hit? Find(string pattern, Rect area)
            {
                foreach (var hit in OcrLabels.Find(words, pattern, area))
                    if (OcrLabels.SameGlyphs(evidence, current, hit.Bounds, dark: true)) return hit;
                return null;
            }
            bool Label(string pattern, Rect area, ScreenPoint point) => Find(pattern, area) is not null && Tap(point);
            bool list = Find("方案选择", new(500, 105, 280, 50)) is not null;
            if (Find("小队搭配", new(80, 0, 280, 83)) is not null &&
                Find("当前方案[:：]?0/", new(0, 590, 280, 54)) is not null)
                throw Missing();
            bool page = !list && (setupVisible || Find("默认模式选择", new(880, 10, 185, 70)) is not null &&
                Find("方案列表", new(275, 640, 200, 80)) is not null);
            if (list) return;
            // A modal takes precedence over the still-visible page behind it.
            if (stage == Stage.Equip && Find(EquipQuestionPattern, EquipQuestion) is { } question &&
                Find("^取消$", EquipCancelLabel) is not null)
            {
                if (equipPressed) return;
                name = question.Text[3..^7];
                if (Find("确定", new(700, 490, 230, 80)) is not null && ConfirmEquip())
                    equipPrompt = frame;
                return;
            }
            if (page)
            {
                if (stage is Stage.Open or Stage.List)
                {
                    if (Label("方案列表", new(275, 640, 200, 80), new(360, 680))) stage = Stage.List;
                    return;
                }
                Rect? selected = SelectedCard(current);
                if (equipPressed && selected is not null && OcrLabels.FindStable(words, evidence, current,
                    "方案保存失败[:：].{1,24}尚未装备武器", new(300, 222, 680, 76)) is { } failure)
                    throw new InvalidOperationException($"{activity}小队 {squad} {failure.Text}，请先在游戏中补齐装备。");
                if (selected is { } card)
                    name ??= Find(".+", new(card.X + 10, card.Y + 20, card.Width - 20, 50))?.Text;
                if (Find("一键上阵", new(1025, 640, 230, 80)) is not null)
                {
                    bool showsUsing = selected is { } activeCard &&
                        Find("[使僅仅]用中", new(30, Math.Max(95, activeCard.Y - 25), 190, 32)) is not null;
                    // An equipped lower scheme can disappear when the left rail scrolls after a successful commit.
                    bool equipped = equipPressed &&
                        OcrLabels.FindStable(words, evidence, current, "方案装备成功", new(490, 225, 300, 70)) is not null;
                    if (showsUsing || equipped)
                    {
                        name ??= $"方案 {squad}";
                        if (Tap(new(45, 35))) stage = Stage.Return;
                    }
                    else if (revealAttempts < 4)
                    {
                        // If the toast was missed (or the squad was already equipped), scroll only the left rail.
                        bool towardsBottom = (squad > 4) == (revealAttempts < 2);
                        if (touch.Swipe(frame, new(125, towardsBottom ? 522 : 275), new(125, towardsBottom ? 275 : 522)))
                        {
                            revealAttempts++;
                            nextAction = now + Qpc.Milliseconds(760);
                        }
                    }
                    return;
                }
                if (!equipPressed && selected is not null && Label("启用方案", new(1025, 640, 230, 80), new(1135, 680)))
                    stage = Stage.Equip;
                return;
            }
            if (stage != Stage.Open || !screen.Is(GameScene.TeamRoom)) return;
            if (activity == "讨伐鬼族")
            {
                if (Find("小队", new(470, 660, 77, 55)) is not null &&
                    Find("武器", new(580, 660, 95, 55)) is not null) Tap(new(495, 656));
                else Label("战斗部署", new(408, 645, 112, 75), new(449, 663));
            }
            else if (DeploymentArrow(current, 998)) Tap(new(490, 663));
            else if (DeploymentArrow(current, 438)) Tap(new(420, 660));
        }

        void ChooseFromList()
        {
            var buttons = ReadButtons(current);
            if (buttons.Length == 0 || ReadPage(current) is not { } pager) return;
            int targetPage = (squad - 1) / 15;
            if (targetPage >= pager.Count) throw Missing();
            if (pager.Index != targetPage)
            {
                bool rewind = pager.Index > targetPage;
                if (touch.Swipe(frame, new(rewind ? 400 : 900, 350),
                    new(rewind ? 900 : 400, 350), durationMs: 420)) nextAction = now + Qpc.Milliseconds(850);
                return;
            }
            var target = buttons.FirstOrDefault(button => button.Slot == (squad - 1) % 15);
            if (target.Bounds.Width == 0) throw Missing();
            if (!target.Selected)
                Tap(new(target.Bounds.X + target.Bounds.Width / 2, target.Bounds.Y + target.Bounds.Height / 2));
            else if (Tap(new(825, 612))) stage = Stage.Preview;
        }

        bool Tap(ScreenPoint point, TaskCompletionSource<bool>? pressed = null)
        {
            if (!screen.TapAt(point, touch, holdMs: 70, pressed: pressed)) return false;
            nextAction = now + Qpc.Milliseconds(700);
            return true;
        }
    }

    internal static bool CanRepeatEquip(FrameStamp prompt, FrameStamp frame, Task<bool>? pressed, Mat evidence, Mat current) =>
        pressed is { IsCompletedSuccessfully: true, Result: false } &&
        frame.Generation == prompt.Generation && frame.Sequence > prompt.Sequence &&
        frame.CapturedAt > prompt.CapturedAt && frame.CapturedAt - prompt.CapturedAt <= Qpc.Milliseconds(1500) &&
        Cv2.Norm(evidence, current, NormTypes.INF) == 0;

    private static bool IsList(Mat image, bool rgba) =>
        Gold(image, 300, 118, rgba) && Gold(image, 1005, 118, rgba) &&
        Gold(image, 760, 603, rgba) && Blue(image, 375, 602, rgba);

    // The dimmed setup behind an equip prompt no longer matches the setup controls.
    // While selection owns this screen, leave its prompt to the existing OCR checks.
    internal static bool ActiveOverlay(Mat rgba) => RecoveryPoint(rgba) is not null || HasPromptBorders(rgba);

    private static bool HasPromptBorders(Mat rgba) =>
        WeekendVision.Share(rgba, new(250, 249, 815, 3),
            static p => WeekendVision.Minimum(p) > 225) >= .9 &&
        WeekendVision.Share(rgba, new(250, 464, 815, 3),
            static p => WeekendVision.Minimum(p) > 225) >= .9;

    // This visual gate requests OCR only. Other confirmations may share the
    // borders/buttons; recovery must verify the equip question and Cancel.
    internal static bool MightBeEquipPrompt(Mat rgba) =>
        Blue(rgba, 490, 512, rgba: true) && Gold(rgba, 778, 512, rgba: true) &&
        HasPromptBorders(rgba);

    internal static ScreenPoint? RecoveryPoint(Mat rgba)
    {
        if (IsList(rgba, rgba: true)) return new(457, 612);
        return IsSetup(rgba) ? new(45, 35) : null;
    }

    private static bool IsSetup(Mat rgba)
    {
        // Both layouts share this footer and back arrow. The old layout has a
        // mode selector above the cards; the alternate layout has the edit
        // button alongside the list/apply buttons, but no mode selector.
        if (!Blue(rgba, 330, 668, rgba: true) || !Gold(rgba, 1135, 662, rgba: true) ||
            White(new(24, 20, 44, 35)) < .25)
            return false;

        return WeekendVision.Share(rgba, new(1059, 18, 165, 6),
                   static p => p.Item2 > 145 && p.Item2 > p.Item0 + 50) >= .35 ||
            White(new(103, 8, 199, 48)) is >= .12 and <= .40 &&
            WeekendVision.Share(rgba, new(804, 656, 162, 39),
                static p => p.Item2 > 160 && p.Item1 > p.Item0 + 30 && p.Item2 > p.Item1 + 25) >= .55 &&
            WeekendVision.Share(rgba, new(1037, 653, 200, 39),
                static p => p.Item0 > 222 && p.Item1 > 155 && p.Item2 < 145) >= .60;

        double White(Rect area) => WeekendVision.Share(rgba, area,
            static p => WeekendVision.Minimum(p) > 200);
    }

    private static bool Gold(Mat image, int x, int y, bool rgba)
    {
        var p = image.At<Vec4b>(y, x);
        return (rgba ? p.Item0 : p.Item2) > 222 && p.Item1 > 155 && (rgba ? p.Item2 : p.Item0) < 145;
    }

    private static bool Blue(Mat image, int x, int y, bool rgba)
    {
        var p = image.At<Vec4b>(y, x);
        int red = rgba ? p.Item0 : p.Item2, blue = rgba ? p.Item2 : p.Item0;
        return blue > 175 && p.Item1 > red + 30 && blue > p.Item1 + 25;
    }

    private InvalidOperationException Missing() => new($"{activity}小队 {squad} 不存在，请先在游戏的小队方案列表中保存该小队。");

    internal readonly record struct Button(int Slot, Rect Bounds, bool Selected);
    internal static Button[] ReadButtons(Mat bgra)
    {
        using var area = new Mat(bgra, Grid);
        using var bgr = new Mat();
        using var hsv = new Mat();
        using var blue = new Mat();
        using var gold = new Mat();
        using var mask = new Mat();
        Cv2.CvtColor(area, bgr, ColorConversionCodes.BGRA2BGR);
        Cv2.CvtColor(bgr, hsv, ColorConversionCodes.BGR2HSV);
        Cv2.InRange(hsv, new Scalar(90, 100, 210), new Scalar(120, 255, 255), blue);
        Cv2.InRange(hsv, new Scalar(15, 100, 210), new Scalar(40, 255, 255), gold);
        Cv2.BitwiseOr(blue, gold, mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var buttons = new List<Button>();
        foreach (var contour in contours)
        {
            Rect box = Cv2.BoundingRect(contour);
            if (box.Width is < 175 or > 215 || box.Height is < 42 or > 58) continue;
            box.X += Grid.X;
            box.Y += Grid.Y;
            int column = (int)Math.Round((box.X + box.Width / 2 - 397) / 237.0);
            int row = (int)Math.Round((box.Y + box.Height / 2 - 196) / 68.0);
            if (column is < 0 or > 2 || row is < 0 or > 4 ||
                Math.Abs(box.Y + box.Height / 2 - (196 + row * 68)) > 6) continue;
            buttons.Add(new(row * 3 + column, box, Yellow(bgra, box)));
        }
        return buttons.OrderBy(button => button.Slot).ToArray();
    }

    private static bool Yellow(Mat image, Rect box)
    {
        box &= new Rect(0, 0, image.Width, image.Height);
        if (box.Width <= 0 || box.Height <= 0) return false;
        using var area = new Mat(image, box);
        using var mask = new Mat();
        Cv2.InRange(area, new Scalar(0, 145, 215, 0), new Scalar(155, 255, 255, 255), mask);
        return Cv2.CountNonZero(mask) > box.Width * box.Height * .45;
    }

    internal static (int Index, int Count)? ReadPage(Mat image)
    {
        Rect strip = new(450, 510, 380, 30);
        using var area = new Mat(image, strip);
        using var mask = new Mat();
        Cv2.InRange(area, new Scalar(175, 175, 175, 0), new Scalar(255, 255, 255, 255), mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        var diamonds = contours.Select(Cv2.BoundingRect).Where(box => box.Width is >= 14 and <= 24 &&
            box.Height is >= 14 and <= 24).OrderBy(box => box.X).ToArray();
        if (diamonds.Length is < 1 or > 2 || Math.Abs(diamonds.Average(box => box.X + box.Width / 2.0) - 190) > 3)
            return null;
        var selected = new List<int>();
        for (int i = 0; i < diamonds.Length; i++)
        {
            var box = diamonds[i];
            using var center = new Mat(area, new Rect(box.X + box.Width / 2 - 1, box.Y + box.Height / 2 - 1, 3, 3));
            Scalar mean = Cv2.Mean(center);
            if (mean.Val0 > 230 && mean.Val1 > 230 && mean.Val2 > 230) selected.Add(i);
        }
        return selected.Count == 1 ? (selected[0], diamonds.Length) : null;
    }

    private static Rect? SelectedCard(Mat image)
    {
        using var area = new Mat(image, new Rect(25, 105, 205, 495));
        using var mask = new Mat();
        Cv2.InRange(area, new Scalar(0, 145, 215, 0), new Scalar(155, 255, 255, 255), mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        // The left rail may leave the selected last-row card clipped at its viewport edge.
        // The caller still confirms its using badge and the equip button before returning.
        var cards = contours.Select(Cv2.BoundingRect).Where(box => box.Width > 150 &&
            (box.Height is > 45 and < 100 || box.Height is >= 16 and <= 45 && box.Bottom is >= 468 and <= 472)).ToArray();
        if (cards.Length != 1) return null;
        Rect card = cards[0];
        return new(card.X + 25, card.Y + 105, card.Width, card.Height);
    }

    private static bool DeploymentArrow(Mat image, int left)
    {
        using var area = new Mat(image, new Rect(left, 635, 35, 47));
        using var mask = new Mat();
        Cv2.InRange(area, new Scalar(135, 135, 180, 0), new Scalar(255, 255, 255, 255), mask);
        Cv2.FindContours(mask, out Point[][] contours, out _, RetrievalModes.External, ContourApproximationModes.ApproxSimple);
        return contours.Select(Cv2.BoundingRect).Any(box => box.Width is >= 17 and <= 23 && box.Height is >= 25 and <= 34);
    }

    public void Dispose()
    {
        current.Dispose();
        evidence.Dispose();
    }
}
