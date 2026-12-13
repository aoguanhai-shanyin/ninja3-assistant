using System.Diagnostics;
using System.Text.Json;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class HayabusaReplay
{
    public static object VerifyHitLog(string hitPath, string unhurtPath, int x, int y)
    {
        using var hit = LoadImage(hitPath);
        using var unhurt = LoadImage(unhurtPath);
        using var log = new HayabusaDamageLog();
        var body = new PlayerBody(x - 40, y - 40, x + 40, y + 40, .8f);
        var frame = new FrameStamp(1, 1, Qpc.Milliseconds(1000));
        log.TrackPress(nameof(HayabusaMove.FlipDown), frame, Task.FromResult(false), new());
        log.TrackPress(nameof(HayabusaMove.FlipUp), frame, Task.FromResult(true), new() { Started = Qpc.Milliseconds(950) });
        log.TrackPress(nameof(HayabusaMove.Jump), frame, Task.FromResult(true), new() { Started = Qpc.Milliseconds(1100) });
        Observe(hit, 1, 1000);
        Observe(hit, 2, 1070);
        Observe(unhurt, 3, 1120);
        Observe(unhurt, 4, 1170);
        Observe(hit, 5, 1210);
        Observe(hit, 6, 1260, relayed: true);
        var events = new List<HayabusaHitEvent>();
        log.Dispose();
        log.Report(events.Add);
        if (events.Count != 3 || events[0] is not { Frame: 1, Role: "主忍", LastDodge: "FlipUp", SinceDodgeMs: 50 } ||
            events[1] is not { Frame: 5, Role: "主忍", LastDodge: "Jump", SinceDodgeMs: 110 } ||
            events[2] is not { Frame: 6, Role: "接力", LastDodge: null })
            throw new InvalidDataException($"受伤日志未正确区分连续红闪、无伤帧或实际按下。记录 {events.Count} 条。");
        return new { passed = true, events };

        void Observe(Mat image, long sequence, int at, bool relayed = false)
        {
            var screen = new GameScreen(new(sequence, 1, Qpc.Milliseconds(at)), GameScene.Battle, Player: body, RopeHeight: 440);
            var plan = HayabusaTeachingDodge.GroundSlam1;
            if (!SpinWait.SpinUntil(() => log.TryObserve(screen, image, Qpc.Milliseconds(at), relayed,
                (plan.Id, plan.Name)), TimeSpan.FromSeconds(2)))
                throw new TimeoutException("异步受伤检测没有释放采样槽。");
        }

        static Mat LoadImage(string path)
        {
            using var bgr = Cv2.ImRead(path);
            if (bgr.Size() != new Size(FrameLoop.Width, FrameLoop.Height))
                throw new InvalidDataException("受伤日志回放需要 1280×720 画面。");
            return bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
        }
    }

    public static object VerifyAsyncHitLog()
    {
        using var processing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        using var log = new HayabusaDamageLog(() => { processing.Set(); release.Wait(); });
        using var frame = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC4, Scalar.All(0));
        var body = new PlayerBody(603, 410, 683, 490, .8f);
        var red = new Scalar(210, 10, 10, 255);
        Cv2.Line(frame, new Point(631, 380), new Point(655, 380), red);
        Cv2.Line(frame, new Point(631, 390), new Point(655, 390), red);
        var originalHit = HayabusaHitVision.Read(frame, body) ?? throw new InvalidDataException("合成帧未识别到红闪。");
        var stamp = new FrameStamp(1, 1, Qpc.Milliseconds(1000));
        var screen = new GameScreen(stamp, GameScene.Battle, Player: body);
        try
        {
            if (!log.TryObserve(screen, frame, stamp.CapturedAt, false, null) || !processing.Wait(TimeSpan.FromSeconds(2)))
                throw new InvalidDataException("受伤调试线程未接收第一帧。");
            // The producer can recycle the original Mat immediately after submission.
            frame.SetTo(Scalar.All(0));
            long start = Stopwatch.GetTimestamp();
            for (int i = 0; i < 1000; i++)
                if (log.TryObserve(screen with { Frame = stamp with { Sequence = i + 2 } }, frame, stamp.CapturedAt, false, null))
                    throw new InvalidDataException("检测线程忙时不应接收新画面。");
            double busySubmitUs = Stopwatch.GetElapsedTime(start).TotalMicroseconds / 1000;
            release.Set();
            log.Dispose();
            var hits = new List<HayabusaHitEvent>();
            log.Report(hits.Add);
            if (hits.Count != 1 || hits[0].Frame != 1 || hits[0].Hit != originalHit)
                throw new InvalidDataException("异步日志未保留第一帧，或坐标不同于原图检测。");
            return new { passed = true, accepted = 1, droppedWhileBusy = 1000, busySubmitUs, hit = originalHit };
        }
        finally { release.Set(); }
    }

    public static object VerifySlamOpening(string path, string? expectedFrames, int form)
    {
        using var recording = new VideoCapture(path);
        if (!recording.IsOpened() || recording.Fps <= 0) throw new InvalidDataException("无法读取砸地板回放。");
        using var image = new Mat();
        using var upright = new Mat();
        using var opening = new HayabusaSlamOpening();
        var expectedPlan = form == 2 ? HayabusaTeachingDodge.GroundSlam2 : HayabusaTeachingDodge.GroundSlam1;
        var found = new List<int>();
        int frames = 0;
        while (recording.Read(image))
        {
            Cv2.Resize(image, upright, new Size(FrameLoop.Width, FrameLoop.Height));
            var stamp = new FrameStamp(frames + 1, 1, Qpc.Milliseconds(1000) + (long)(frames / recording.Fps * Stopwatch.Frequency));
            if (opening.Read(stamp, upright, rgba: false) == expectedPlan) found.Add(frames);
            frames++;
        }
        int[] expected = expectedFrames?.Split(',').Select(int.Parse).ToArray() ?? [];
        if (!found.SequenceEqual(expected))
            throw new InvalidDataException($"砸地板识别帧不符。预期 {string.Join(", ", expected)}，实际 {string.Join(", ", found)}。");
        return new { passed = true, frames, openings = found };
    }

    public static object VerifyNinjutsuHud(string assets, string readyPath, string cooldownPath, string? whiteChargePath)
    {
        using var reader = new BountyBattleReader(assets);
        var charged = Read(readyPath);
        if (charged.Ready != new ScreenPoint(55, 62) || charged.FollowUp is not null)
            throw new InvalidDataException($"紧凑忍术按钮未正确就绪：{charged}。");
        var cooldown = Read(cooldownPath);
        if (cooldown.Ready is not null || cooldown.FollowUp is not null)
            throw new InvalidDataException($"忍术冷却时仍产生释放点：{cooldown}。");
        ScreenPoint? whiteCharge = null;
        if (whiteChargePath is not null)
        {
            whiteCharge = Read(whiteChargePath).Ready;
            if (whiteCharge is not { X: >= 70 and <= 78, Y: >= 371 and <= 380 })
                throw new InvalidDataException($"白色满环未正确识别：{whiteCharge}。");
        }
        return new { passed = true, checks = whiteChargePath is null ? 2 : 3, charged = charged.Ready, cooldown = cooldown.Ready, whiteCharge };

        (ScreenPoint? Ready, ScreenPoint? FollowUp) Read(string path)
        {
            using var bgr = Cv2.ImRead(path);
            if (bgr.Size() != new Size(FrameLoop.Width, FrameLoop.Height))
                throw new InvalidDataException($"忍术回放需要 1280×720 的画面：{path}。");
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            return reader.ReadNinjutsu(rgba, onRope: true, allowWhiteCharge: true);
        }
    }

    public static object VerifyFreeRelay(string assets, string relayPath, string settlementPath, string? resumedBattle)
    {
        using var relayImage = Cv2.ImRead(relayPath);
        using var settlementImage = Cv2.ImRead(settlementPath);
        if (relayImage.Size() != new Size(FrameLoop.Width, FrameLoop.Height) || settlementImage.Size() != relayImage.Size())
            throw new InvalidDataException("接力回放需要 1280×720 的接力和结算画面。");

        using var relay = relayImage.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var settlement = settlementImage.CvtColor(ColorConversionCodes.BGR2RGBA);
        using var view = new HayabusaTrialView(assets);
        var selected = view.FreeRelayNinja(relay);
        if (selected != new ScreenPoint(442, 350))
            throw new InvalidDataException($"免费训练接力未选中首位忍者：{selected}。");
        if (view.FreeRelayNinja(settlement) is not null)
            throw new InvalidDataException("隼白结算画面被误认为免费接力。");

        // Keep the blue badge, the first six characters, countdown and portraits. Remove only 免费.
        Vec4b blue = relay.At<Vec4b>(598, 539);
        Cv2.Rectangle(relay, new Rect(680, 584, 50, 28), new Scalar(blue.Item0, blue.Item1, blue.Item2, blue.Item3), -1);
        if (view.FreeRelayNinja(relay) is not null)
            throw new InvalidDataException("遮住“免费”二字后仍允许选择接力忍者。");
        ScreenPoint? relayedNinjutsu = null;
        if (resumedBattle is not null)
        {
            using var resumed = Cv2.ImRead(resumedBattle);
            if (resumed.Size() != relayImage.Size()) throw new InvalidDataException("接力后的画面尺寸不符。");
            using var rgba = resumed.CvtColor(ColorConversionCodes.BGR2RGBA);
            relayedNinjutsu = HayabusaTrialView.ChargedNinjutsu(rgba);
            if (relayedNinjutsu != new ScreenPoint(74, 374) ||
                HayabusaTrialView.ChargedNinjutsu(settlement) is not null)
                throw new InvalidDataException("接力后的忍术充能识别与实帧不符。");
        }
        return new { passed = true, checks = resumedBattle is null ? 3 : 5, selected, relayedNinjutsu };
    }

    public static object VerifyRope(string path, int expectedY, int previousY)
    {
        using var gray = Cv2.ImRead(path, ImreadModes.Grayscale);
        if (gray.Size() != new Size(FrameLoop.Width, FrameLoop.Height))
            throw new InvalidDataException("绳索回放需要 1280×720 的画面。");
        int? actualY = HayabusaGuidance.FindRope(gray);
        if (!actualY.HasValue && previousY >= 0)
            actualY = HayabusaGuidance.FindDimRopeNear(gray, previousY);
        if (expectedY < 0 ? actualY.HasValue : actualY is null || Math.Abs(actualY.Value - expectedY) > 4)
            throw new InvalidDataException($"绳索回放预期纵坐标 {expectedY}，实际为 {actualY?.ToString() ?? "未识别"}。");
        return new { verified = true, expectedY, actualY };
    }

    public static async Task<object> VerifyTrial(string assets, string opening, string nextOpening, string settlement)
    {
        using var vision = await HayabusaVisionSession.LoadAsync(assets, offlineCpu: true);
        byte[][] samples = new[] { opening, nextOpening, settlement }.Select(path =>
        {
            using var bgr = Cv2.ImRead(path);
            if (bgr.Size() != new Size(1280, 720)) throw new InvalidDataException($"训练证据画面尺寸不符 {path}。");
            using var rgba = bgr.CvtColor(ColorConversionCodes.BGR2RGBA);
            Cv2.Flip(rgba, rgba, FlipMode.X);
            byte[] bytes = new byte[FrameLoop.BufferSize];
            System.Runtime.InteropServices.Marshal.Copy(rgba.Data, bytes, 0, bytes.Length);
            return bytes;
        }).ToArray();
        using (var first = Cv2.ImRead(opening))
        using (var second = Cv2.ImRead(nextOpening))
        {
            var motion = new HayabusaFrameMotion();
            if (!motion.Observe(first, Qpc.Milliseconds(100)) || motion.Observe(first, Qpc.Milliseconds(351)) ||
                !motion.Observe(second, Qpc.Milliseconds(371)))
                throw new InvalidDataException("训练回放的停帧与恢复状态不符。");
        }
        int activePresses = await Run(observe: false);
        int observedPresses = await Run(observe: true);
        return new { passed = true, activePresses, observedPresses, stalledFrameRecovered = true };

        async Task<int> Run(bool observe)
        {
            var transitions = new List<string>();
            using var policy = new HayabusaTrial(assets, vision.Player, vision.Attacks, observe, transitions.Add);
            var mock = new MockTouch();
            using var touch = new TouchLoop(mock);
            await touch.Initialized;
            for (int i = 1; i <= 9; i++)
            {
                if (!touch.TryStamp(i, out var stamp)) throw new InvalidOperationException("无法为训练回放构造帧。");
                policy.Recognize(stamp, samples[i == 9 ? 2 : i % 2]);
                policy.Decide(stamp, touch);
                await Task.Delay(20);
            }
            await touch.Pause();
            if (!policy.Completion.IsCompletedSuccessfully || policy.Current?.Scene != GameScene.Settlement)
                throw new InvalidDataException("训练回放未确认隼白结算。");
            if (observe ? mock.DownCount != 0 : !mock.Presses.Any(point => point.X is 190 or 1090))
                throw new InvalidDataException($"训练回放的模拟触控次数与模式不符，observe={observe} presses={mock.DownCount}，{string.Join(' ', transitions)}。");
            return mock.DownCount;
        }

    }

    public static object Verify(string assets, string? recording)
    {
        using var catalog = JsonDocument.Parse(File.ReadAllText(Path.Combine(assets, "hayabusa-boards.json")));
        var entries = catalog.RootElement.GetProperty("boards").EnumerateArray().ToArray();
        foreach (var entry in entries)
        {
            string id = entry.GetProperty("id").GetString()!;
            if (!HayabusaRecipe.Catalog.TryGetValue(id, out var recipe) || recipe.Phase != entry.GetProperty("phase").GetString())
                throw new InvalidDataException($"缺少与识别库匹配的板型策略 {id}。");
        }
        if (entries.Length != HayabusaRecipe.Catalog.Count) throw new InvalidDataException("板型策略和识别目录数量不同。");
        var dodge = new HayabusaBoardDodge();
        var grounded = new RopePosition(420, 393, 425, false, true);
        var air = grounded with { Y = 345, Airborne = true, Grounded = false };
        var below = grounded with { Y = 460, Grounded = false };
        var shuriken = new HayabusaObject("shuriken", new(410, 373, 435, 403, .9f));
        HayabusaTrack[] near = [new(1, shuriken, 422.5, 388, -100, 0, 3)];
        HayabusaBoard Board(string id, int at, long epoch = 1, float progress = .2f) =>
            new(id, id, HayabusaRecipe.Catalog[id].Phase, .95f, .15f, progress, true, epoch, Qpc.Milliseconds(at));
        int checks = 0;
        void Expect(HayabusaMove? wanted, HayabusaBoard board, RopePosition position, int at, HayabusaTrack[] tracks, int jumps = 0)
        {
            var actual = dodge.Observe(board, position, tracks, Qpc.Milliseconds(at), jumps);
            if (actual != wanted)
                throw new InvalidDataException($"{board.Id} / {at}ms 应为 {wanted}，实际为 {actual}。");
            checks++;
        }
        Expect(null, Board("p1_shuriken_2", 500) with { Margin = .001f }, grounded, 500, near);
        Expect(HayabusaMove.FlipDown, Board("p1_shuriken_2", 600), grounded, 600, near);
        // An unsubmitted proposal cannot advance the board.
        Expect(HayabusaMove.FlipDown, Board("p1_shuriken_2", 800), grounded, 800, near);
        dodge.Accepted(HayabusaMove.FlipDown, Qpc.Milliseconds(800));
        Expect(null, Board("p1_shuriken_2", 980), grounded, 980, near);
        Expect(null, Board("p1_shuriken_2", 1000), below, 1000, near);
        var passed = near[0] with { X = 344, Vx = -450 };
        Expect(HayabusaMove.FlipUp, Board("p1_shuriken_2", 1040), below, 1040, [passed]);
        dodge.Accepted(HayabusaMove.FlipUp, Qpc.Milliseconds(1040));
        Expect(null, Board("p1_shuriken_2", 1200), grounded, 1200, near);
        Expect(HayabusaMove.FlipDown, Board("p1_shuriken_2", 1300), grounded, 1300, [near[0] with { Id = 2 }]);
        Expect(HayabusaMove.Jump, Board("p1_shuriken_2", 1400, epoch: 2, progress: .8f), grounded, 1400, near);
        Expect(null, Board("p1_shuriken_2", 1500, epoch: 2, progress: .9f), grounded, 1500, []);
        Expect(null, Board("p1_shuriken_2", 1650, epoch: 2, progress: .9f), grounded, 1650, []);
        Expect(HayabusaMove.FlipDown, Board("p1_shuriken_2", 1750, epoch: 2), grounded, 1750, [near[0] with { Id = 3 }]);
        Expect(HayabusaMove.Drop, Board("p4_transition", 1900, epoch: 3), air, 1900, []);
        dodge.Accepted(HayabusaMove.Drop, Qpc.Milliseconds(1900));
        Expect(null, Board("p4_transition", 2100, epoch: 3), air, 2100, []);
        Expect(HayabusaMove.Jump, Board("p4_transition", 2200, epoch: 3), grounded, 2200, []);
        Expect(null, Board("p4_transition", 2300, epoch: 3), grounded, 2300, [], jumps: 4);
        Expect(HayabusaMove.FlipDown, Board("p1_shuriken_4", 2400, epoch: 4), grounded, 2400, near);
        dodge.Accepted(HayabusaMove.FlipDown, Qpc.Milliseconds(2400));
        Expect(HayabusaMove.Roll, Board("p1_shuriken_4", 2600, epoch: 4), below, 2600, near);
        dodge.Accepted(HayabusaMove.Roll, Qpc.Milliseconds(2600));
        Expect(null, Board("p1_shuriken_4", 2780, epoch: 4), below, 2780, near);
        Expect(null, Board("p1_shuriken_4", 2850, epoch: 4), below with { X = 427 }, 2850, near);
        Expect(HayabusaMove.FlipUp, Board("p1_shuriken_4", 2890, epoch: 4), below with { X = 427 }, 2890, [passed]);
        dodge.Accepted(HayabusaMove.FlipUp, Qpc.Milliseconds(2890));
        foreach (int at in new[] { 3000, 3250, 3450, 3600 })
            Expect(null, Board("p1_shuriken_4", at, epoch: 4), below, at, near);
        Expect(HayabusaMove.Jump, Board("p1_shuriken_4", 3650, epoch: 4), grounded, 3650, near);
        var flash = near[0] with { Object = shuriken with { Kind = "flash" }, X = 650, Vx = -400 };
        Expect(null, Board("p1_flash", 3800, epoch: 5), grounded, 3800, [flash]);
        Expect(HayabusaMove.FlipDown, Board("p1_flash", 3900, epoch: 5), grounded, 3900, [flash with { X = 490 }]);
        var wide = shuriken with { Body = new(340, 373, 500, 403, .9f) };
        Expect(null, Board("p2_illusion_shuriken_1", 4000, epoch: 6), grounded, 4000, [near[0] with { Object = wide }]);
        Expect(HayabusaMove.Jump, Board("p2_illusion_shuriken_1", 4100, epoch: 6), grounded, 4100, near);
        var fire = near[0] with { Object = shuriken with { Kind = "fire" }, Y = 445, Vx = 0, Vy = 30 };
        Expect(HayabusaMove.Jump, Board("p1_fire_1", 4200, epoch: 7), grounded, 4200, [fire]);
        Expect(HayabusaMove.Jump, Board("p1_fire_1", 4300, epoch: 7), grounded, 4300, [fire with { Id = 2 }]);
        Expect(HayabusaMove.Jump, Board("p1_fire_1", 4400, epoch: 7), grounded, 4400, [fire with { Id = 3, Y = 355, Vy = 0 }]);
        Expect(null, Board("p1_fire_1", 4450, epoch: 7), grounded, 4420, near);
        // The 185 replay shows a blade diving left from (530,355) through (435,440) in frames 474–475.
        var underRope = new RopePosition(360, 455, 425, false, false);
        var diving = near[0] with { X = 530, Y = 355, Vx = -860, Vy = 765 };
        var acrossRope = near[0] with { X = 425, Y = 389, Vx = -280, Vy = 0 };
        var departing = acrossRope with { Vx = 900 };
        var crossingFire = acrossRope with { Object = shuriken with { Kind = "fire" } };
        if (HayabusaBoardDodge.CanFlipUp(underRope, [acrossRope]) ||
            !HayabusaBoardDodge.CanFlipUp(underRope, [diving]) ||
            !HayabusaBoardDodge.CanFlipUp(underRope, [departing]) ||
            HayabusaBoardDodge.CanFlipUp(underRope, [departing, crossingFire]))
            throw new InvalidDataException("A returning shuriken flip must follow the open side of the rope.");
        checks += 4;
        var upperSlash = acrossRope with { Object = acrossRope.Object with { Kind = "slash" } };
        if (HayabusaBoardDodge.CanFlipUp(underRope, [upperSlash]) ||
            !HayabusaBoardDodge.CanFlipUp(underRope, [upperSlash with { Vx = 900 }]))
            throw new InvalidDataException("上方刀浪仍在逼近时应保留绳下等待。");
        checks += 2;
        using var guidance = new HayabusaGuidance(assets);
        using var arena = new Mat(FrameLoop.Height, FrameLoop.Width, MatType.CV_8UC3, Scalar.All(110));
        var runner = new PlayerBody(380, 375, 420, 435, 1);
        ReadSlash(1, 720, runner);
        if (ReadSlash(2, 660, null).Point is not null)
            throw new InvalidDataException("角色暂时被遮挡时发出了触点。");
        var recovered = ReadSlash(3, 600, runner);
        if (recovered.Point is null || recovered.Move is not (HayabusaMove.Jump or HayabusaMove.FlipDown))
            throw new InvalidDataException($"角色重新可见时没有躲开持续逼近的横斩：{recovered.Move}。");
        checks += 2;
        guidance.Reset();
        ReadSlash(1, 720, runner);
        ReadSlash(2, 660, runner);
        if (ReadSlash(3, 600, runner, rightUp: true).Point is not null)
            throw new InvalidDataException("右键已变为上翻时不能把它当作跳跃发出。");
        if (ReadSlash(4, 540, runner).Point is null)
            throw new InvalidDataException("按键和姿态重新一致后没有及时避让。");
        checks += 2;
        guidance.Reset();
        ReadSlash(1, 720, runner, survival: true);
        ReadSlash(2, 660, runner, survival: true);
        if (guidance.EmergencyWeapon is not null)
            throw new InvalidDataException("尚未确认迫近攻击就使用了保命武器。");
        var escape = ReadSlash(3, 600, runner, survival: true);
        if (escape.Move is not (HayabusaMove.Jump or HayabusaMove.FlipDown) ||
            guidance.EmergencyWeapon != new ScreenPoint(380, 628))
            throw new InvalidDataException("危险迫近时须保留原躲避并另行提交就绪武器。");
        guidance.Accepted(new(HayabusaMove.Weapon, guidance.EmergencyWeapon), new(3, 1, Qpc.Milliseconds(1150)));
        ReadSlash(4, 540, runner, survival: true);
        if (guidance.EmergencyWeapon is not null)
            throw new InvalidDataException("同一次横斩耗尽了第二个武器。");
        checks += 3;
        guidance.Reset();
        var rising = runner with { Top = runner.Top - 16, Bottom = runner.Bottom - 16 };
        ReadSlash(1, 720, runner);
        ReadSlash(2, 660, runner);
        ReadSlash(3, 600, rising);
        double? rise = guidance.PlayerVerticalVelocity;
        ReadSlash(4, 600, rising);
        if (rise is not (< -300 and > -340) || guidance.PlayerVerticalVelocity != rise)
            throw new InvalidDataException("重复采样不应把刚测得的起跳速度归零。");
        checks++;
        guidance.Reset();
        var stuck = new PlayerBody(329, 455, 426, 497, .76f);
        for (int i = 1; i <= 8; i++)
        {
            var recovery = ReadSlash(i, 720 - i * 12, stuck);
            if (i < 8 ? recovery.Point is not null : recovery.Move != HayabusaMove.RecoverRope)
                throw new InvalidDataException("绳下角色持续显示跳键时，应先等待短暂过渡，再尝试恢复。");
        }
        checks++;
        VerifyParallelFireTracks();
        checks += 4;
        VerifyShurikenOpening();
        checks += 3;
        VerifyFanCrossing();
        checks += 4;
        checks += VerifyTimedDodge();
        var replay = recording is null ? null : FromRecording(assets, recording);
        return new { passed = true, recipes = entries.Length, checks, replay };

        HayabusaAdvice ReadSlash(int frame, int x, PlayerBody? player, bool rightUp = false, bool survival = false)
        {
            var slash = new HayabusaObject("slash", new(x - 32, 390, x + 32, 420, 1));
            arena.SetTo(Scalar.All(110));
            Cv2.Line(arena, new Point(0, 438), new Point(FrameLoop.Width - 1, 438), Scalar.Black, 5);
            Cv2.Rectangle(arena, new Rect(x - 32, 390, 64, 30), Scalar.White, -1);
            if (survival)
            {
                Cv2.Circle(arena, new(380, 628), 48, Scalar.Black, 4);
                Cv2.Circle(arena, new(900, 628), 48, Scalar.Black, 4);
            }
            GameScreen screen = new(new(frame, 1, Qpc.Milliseconds(1000 + frame * 50)), GameScene.Battle,
                Player: player, Attacks: [slash]);
            return guidance.Evaluate(screen, arena, rgba: false, bossHud: true, rightUp: rightUp, reserveWeapons: survival);
        }
    }

    private static int VerifyTimedDodge()
    {
        var dodge = new HayabusaTimedDodge();
        int checks = 0;
        long origin = Qpc.Milliseconds(10_000), sequence = 0;
        FrameStamp Frame(int ms, long generation = 1) => new(++sequence, generation, origin + Qpc.Milliseconds(ms));
        var steps = new HayabusaTimedStep[] { new(150, HayabusaMove.Jump), new(1450, HayabusaMove.Drop),
            new(4800, HayabusaMove.FlipDown) };
        void Start() => dodge.Start(Frame(0), 7, origin, steps);
        void Check(bool condition)
        {
            if (!condition) throw new InvalidDataException($"板型定时回放第 {checks + 1} 项失败。");
            checks++;
        }
        HayabusaTimedTap? At(int ms, long epoch = 7, long generation = 1)
        {
            var frame = Frame(ms, generation);
            return dodge.Next(frame, epoch, frame.CapturedAt);
        }
        HayabusaTimedTap Expect(int ms, int offset, HayabusaMove move)
        {
            var tap = At(ms);
            Check(tap.HasValue && tap.Value.Move == move && tap.Value.Due == origin + Qpc.Milliseconds(Math.Max(offset, ms))
                && tap.Value.Deadline == origin + Qpc.Milliseconds(offset + 35)
                && tap.Value.ReleaseAt == origin + Qpc.Milliseconds(offset + 60));
            return tap!.Value;
        }

        Start();
        Check(At(49) is null && dodge.Active);
        var jump = Expect(50, 150, HayabusaMove.Jump);
        var pending = new TaskCompletionSource<bool>();
        dodge.Submitted(jump, pending.Task);
        Check(At(150) is null && dodge.Active);
        pending.SetResult(false);
        var retry = Expect(175, 150, HayabusaMove.Jump);
        dodge.Submitted(retry, Task.FromResult(true));
        Check(At(209) is null && dodge.Active);
        Check(At(210) is null && dodge.Active);
        var drop = Expect(1350, 1450, HayabusaMove.Drop);
        dodge.Submitted(drop, Task.FromResult(true));
        Check(At(3000) is null && dodge.Active);
        Check(At(4699) is null && dodge.Active);
        var last = Expect(4700, 4800, HayabusaMove.FlipDown);
        dodge.Submitted(last, Task.FromResult(true));
        Check(At(4859) is null && dodge.Active);
        Check(At(4860) is null && dodge.Completed);

        Start();
        dodge.Submitted(Expect(50, 150, HayabusaMove.Jump), Task.FromResult(false));
        Check(At(186) is null && !dodge.Active && !dodge.Completed);
        Start();
        dodge.Submitted(Expect(50, 150, HayabusaMove.Jump), new TaskCompletionSource<bool>().Task);
        Check(At(211) is null && !dodge.Active);
        Start();
        var stale = Expect(50, 150, HayabusaMove.Jump);
        Check(At(65, generation: 2) is null && !dodge.Active);
        dodge.Submitted(stale, Task.FromResult(true));
        Check(At(150, generation: 2) is null && !dodge.Active);
        Start();
        Check(At(60, epoch: 8) is null && !dodge.Active);
        Start();
        var paused = Expect(50, 150, HayabusaMove.Jump);
        dodge.Cancel();
        dodge.Submitted(paused, Task.FromResult(true));
        Check(At(150) is null && !dodge.Active);

        dodge.Start(Frame(0), 7, origin, [new(100, HayabusaMove.Jump), new(175, HayabusaMove.Drop)]);
        var closePair = Expect(35, 100, HayabusaMove.Jump);
        dodge.Submitted(closePair, Task.FromResult(true));
        Check(At(159) is null); // The next tap is within its lookahead, but the first finger is still reserved.
        var landing = Expect(160, 175, HayabusaMove.Drop);
        dodge.Submitted(landing, Task.FromResult(true));
        Check(At(235) is null && !dodge.Active);
        Start();
        var same = Frame(70);
        Check(dodge.Next(same, 7, same.CapturedAt).HasValue && dodge.Next(same, 7, same.CapturedAt) is null);
        Check(At(2500) is null && !dodge.Active);
        return checks;
    }

    private static void VerifyFanCrossing()
    {
        var crossing = new HayabusaFanCrossing();
        // A12 frames 4916–4917. Upper crescents cross the rope while the player waits below.
        var upperLeader = new RopePosition(401, 399, 359, false, false);
        var upperStart = new[] { Slash(752, 298, 882, 389), Slash(923, 254, 1062, 353), Slash(751, 266, 864, 362) };
        if (crossing.Read(upperLeader, upperStart, Qpc.Milliseconds(1000)) != HayabusaCrossing.Unclear ||
            crossing.Read(upperLeader with { X = 397, Y = 406 }, [Slash(650, 286, 800, 382)], Qpc.Milliseconds(1101))
                != HayabusaCrossing.StayBelow)
            throw new InvalidDataException("绳上扇浪尚未通过时不能上翻。");

        crossing.Reset();
        // A13 frames 1228–1229. The entire fan advances on the lower side, faster than the individual tracks.
        var lowerStart = new[] { Slash(688, 385, 770, 475), Slash(720, 381, 800, 461), Slash(778, 373, 822, 423) };
        var lowerNext = new[] { Slash(512, 413, 656, 575), Slash(600, 415, 708, 531), Slash(642, 405, 724, 501) };
        crossing.Read(new(374, 406, 362, false, false), lowerStart, Qpc.Milliseconds(2000));
        if (crossing.Read(new(369, 442, 386, false, false), lowerNext, Qpc.Milliseconds(2101)) != HayabusaCrossing.FlipUp)
            throw new InvalidDataException("绳下整组扇浪逼近且绳上空闲时应提前上翻。");
        crossing.Reset();
        crossing.Read(new(374, 406, 362, false, false), lowerStart, Qpc.Milliseconds(3000));
        if (crossing.Read(new(369, 442, 386, false, false), [.. lowerNext, Slash(230, 309, 344, 396)],
                Qpc.Milliseconds(3101)) != HayabusaCrossing.StayBelow)
            throw new InvalidDataException("双层扇同时靠近时不能按单侧扇上翻。");

        crossing.Reset();
        // 50% damage run, frames 1322–1324. The first upper edge is visible through one missed frame.
        crossing.Read(new(601, 385, 429, false, true), [Slash(923, 348, 1050, 457)], Qpc.Milliseconds(4000));
        crossing.Read(new(604, 399, 443, false, true), [], Qpc.Milliseconds(4101));
        if (crossing.Read(new(603, 411, 456, false, true), [Slash(684, 327, 776, 435), Slash(740, 321, 840, 429)],
                Qpc.Milliseconds(4201)) != HayabusaCrossing.FlipDown)
            throw new InvalidDataException("已确认绳上扇浪逼近时，绳下空闲应及时下翻。");

        static HayabusaObject Slash(float x1, float y1, float x2, float y2) => new("slash", new(x1, y1, x2, y2, .65f));
    }

    private static void VerifyShurikenOpening()
    {
        var reader = new HayabusaShurikenOpening();
        // max10: the first four rows are shared with form one. Frame 5087 adds the upper half-step.
        if (Read(1, 0, -290) is not null || Read(1, 83, -290, -171) is not null ||
            Read(1, 267, -283, -182, -57) is not null ||
            Read(1, 417, -281, -225, -179, -60, 34) != Qpc.Milliseconds(1000))
            throw new InvalidDataException("手里剑四式应在高位两层之间出现新镖后保留首枚时间。");
        if (Read(2, 0, 56) is not null || Read(2, 100, 56, -48) is not null ||
            Read(2, 200, 56, -48, -168) is not null || Read(2, 300, -274, -168, -48) is not null)
            throw new InvalidDataException("从下到上增生的手里剑三式不可当作四式。");
        if (Read(3, 0, -272, -168, -48) is not null || Read(3, 100, -272, -168, -48) is not null)
            throw new InvalidDataException("错过起手的成熟手里剑列不可直接启动四式时序。");
        // The teaching clip's first form, frames 3298, 3304, 3306, 3316 and 3330.
        if (Read(4, 0, -225) is not null || Read(4, 200, -227, -145) is not null ||
            Read(4, 267, -233, -139, -36, 46) is not null || Read(4, 600, -225, -133, -44, 39) is not null ||
            Read(4, 1067, -220, -135, -41, 46) is not null)
            throw new InvalidDataException("教学一式的首列不应触发四式按键。");

        long? Read(long generation, int at, params int[] offsets) => reader.Read(new GameScreen(
            new(at / 100 + 1, generation, Qpc.Milliseconds(1000 + at)), GameScene.Battle, RopeHeight: 388,
            Attacks: offsets.Select(y => new HayabusaObject("shuriken", new(975, 368 + y, 1015, 408 + y, .8f))).ToArray()));
    }

    private static void VerifyParallelFireTracks()
    {
        // The first four detections in the 185 fire volley, replay frames 693–696 at 1280×720.
        var tracker = new HayabusaTracks();
        var start = tracker.Update([Bolt(1003, 373, 135, 55), Bolt(1037, 452, 137, 75)], Qpc.Milliseconds(1000));
        tracker.Update([Bolt(952, 367, 128, 53), Bolt(999, 460, 155, 64)], Qpc.Milliseconds(1097));
        var fast = tracker.Update([Bolt(650, 363, 164, 43), Bolt(732, 471, 243, 59)], Qpc.Milliseconds(1196));
        var next = tracker.Update([Bolt(1079, 405, 124, 80), Bolt(529, 370, 180, 44),
            Bolt(605, 465, 244, 67)], Qpc.Milliseconds(1296));
        if (fast[0].Id != start[0].Id || fast[1].Id != start[1].Id || fast.Any(t => t.Hits != 3))
            throw new InvalidDataException("成对火束加速后没有保留各自的飞行轨迹。");
        if (next[0].Hits != 1 || next[1].Id != start[0].Id || next[2].Id != start[1].Id ||
            next[1].Hits != 4 || next[2].Hits != 4)
            throw new InvalidDataException("新出现的火束与已发射的上下两排火束发生串轨。");
        CheckNewTrack("fire", 471);
        CheckNewTrack("blackfire", 363);

        void CheckNewTrack(string kind, float y)
        {
            tracker.Reset();
            tracker.Update([Bolt(1003, 373, 135, 55, kind)], Qpc.Milliseconds(1000));
            tracker.Update([Bolt(952, 367, 128, 53, kind)], Qpc.Milliseconds(1097));
            if (tracker.Update([Bolt(650, y, 164, 43, kind)], Qpc.Milliseconds(1196))[0].Hits != 1)
                throw new InvalidDataException($"错误延续了 {kind} 在高度 {y} 的轨迹。");
        }

        static HayabusaObject Bolt(float x, float y, float w, float h, string kind = "fire") =>
            new(kind, new(x - w / 2, y - h / 2, x + w / 2, y + h / 2, 1));
    }

    // The recognizer receives only recorded geometry. Legacy labels are used after inference for comparison.
    private static object FromRecording(string assets, string path)
    {
        var recognizer = new HayabusaBoards(assets);
        var dodge = new HayabusaBoardDodge();
        var tracker = new HayabusaTracks();
        Dictionary<string, int> recognized = [], suggestions = [];
        int frames = 0, objects = 0, bothLocked = 0, sameLabel = 0, accepted = 0, jumps = 0;
        foreach (string line in File.ReadLines(path))
        {
            using var doc = JsonDocument.Parse(line);
            var row = doc.RootElement;
            if (!row.TryGetProperty("screen", out var screen) || screen.ValueKind != JsonValueKind.Object ||
                !row.TryGetProperty("capture_time", out var captured) || !captured.TryGetDouble(out double seconds)) continue;
            long now = (long)(seconds * Stopwatch.Frequency);
            frames++;
            if (!screen.GetProperty("active").GetBoolean() || !Number(screen, "rope_y", out double rope))
            {
                recognizer.Reset();
                dodge.Reset();
                tracker.Reset();
                jumps = 0;
                continue;
            }
            List<HayabusaObject> detections = [];
            foreach (var track in row.GetProperty("tracks").EnumerateArray())
            {
                double seen = track.GetProperty("seen").GetDouble();
                if (Math.Abs(seconds - seen) > .005) continue;
                float x = track.GetProperty("x").GetSingle(), y = track.GetProperty("y").GetSingle();
                float w = track.GetProperty("width").GetSingle() / 2, h = track.GetProperty("height").GetSingle() / 2;
                var observation = new HayabusaObject(track.GetProperty("kind").GetString()!, new(x - w, y - h, x + w, y + h, 1));
                detections.Add(observation);
            }
            objects += detections.Count;
            var formation = recognizer.Read(new(frames, 1, now), (int)Math.Round(rope), detections);
            if (formation is { } locked)
            {
                recognized[locked.Id] = recognized.GetValueOrDefault(locked.Id) + 1;
                if (screen.TryGetProperty("board_locked", out var oldLock) && oldLock.ValueKind == JsonValueKind.True)
                {
                    bothLocked++;
                    if (screen.GetProperty("board_id").GetString() == locked.Id) sameLabel++;
                }
            }
            if (!Number(screen, "player_x", out double px) || !Number(screen, "player_y", out double py))
            {
                dodge.Suspend(now);
                tracker.Reset();
                continue;
            }
            var tracks = tracker.Update(detections, now);
            var player = new RopePosition(px, py, (int)Math.Round(rope), screen.GetProperty("airborne").GetBoolean(),
                screen.TryGetProperty("grounded", out var ground) && ground.ValueKind == JsonValueKind.True);
            if (player.Grounded || player.Below) jumps = 0;
            var proposed = dodge.Observe(formation, player, tracks, now, jumps);
            if (proposed is { } move)
                suggestions[move.ToString()] = suggestions.GetValueOrDefault(move.ToString()) + 1;
            if (row.TryGetProperty("sent", out var sent) && sent.ValueKind == JsonValueKind.True &&
                row.GetProperty("suggested_action").TryGetProperty("kind", out var action))
            {
                var historical = action.GetString() switch
                {
                    "jump" => HayabusaMove.Jump, "drop" => HayabusaMove.Drop, "up" => HayabusaMove.FlipUp,
                    "down" => HayabusaMove.FlipDown, "roll" => HayabusaMove.Roll, _ => HayabusaMove.Wait
                };
                if (historical == HayabusaMove.Jump) jumps++;
                if (historical == proposed)
                {
                    dodge.Accepted(historical, now);
                    accepted++;
                }
            }
        }
        if (frames == 0 || objects == 0) throw new InvalidDataException("录像未提供有效的实测攻击轨迹。");
        return new { frames, objects, recognized, suggestions, bothLocked, sameLabel, accepted };

        static bool Number(JsonElement element, string name, out double result)
        {
            result = 0;
            return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out result);
        }
    }
}
