using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class Program
{
    private static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            ProtocolOutput.Start();
            try { return await Run(args); }
            finally { ProtocolOutput.Complete(); }
        }
        catch (Exception error)
        {
            Console.Error.WriteLine(error);
            return 1;
        }
    }

    private static async Task<int> Run(string[] args)
    {
        WorkerCommands? startup = null;
        try
        {
            if (args is ["--help"])
            {
                Emit("help", new[] { "verify", "simulate", "probe", "screenshot", "observe", "hayabusa", "video-probe", "rank-probe",
                    "ocr-probe", "verify-ocr", "verify-ocr-idle", "verify-regional-boss", "verify-regional-boss-policy", "verify-regional-boss-progress", "verify-regional-boss-scheduling", "verify-regional-boss-listening", "verify-regional-boss-performance", "verify-regional-watch", "run", "monthly-probe", "confirm-preset", "confirm-network", "verify-preset",
                    "hayabusa-debug", "hayabusa-video", "verify-monthly", "verify-free", "verify-limited", "verify-house",
                    "verify-friend-rice", "verify-pet", "verify-rank", "verify-village", "verify-shop", "verify-arena",
                    "verify-quiz", "verify-bounty-battle", "bounty-board-probe", "verify-daily-bounty",
                    "hayabusa-attack-probe", "intelligence-portrait-probe", "intelligence-screen-probe",
                    "verify-intelligence", "verify-abyss", "verify-family-abyss-battle", "verify-family-abyss-schedule", "xumi-screen-probe", "weekend-screen-probe",
                    "verify-xumi", "verify-xumi-combat", "verify-weekend", "verify-hayabusa", "boss-profile", "verify-boss-profile",
                    "activity-abi", "verify-activity", "verify-activity-plugins", "verify-activity-settlement", "verify-output", "verify-sdk-session", "verify-network", "verify-invite", "training-probe" });
                return 0;
            }
            string assets = Option("--assets") ?? Path.Combine(AppContext.BaseDirectory, "assets");
            string mode = Required("--mode");
            if (mode != "run" && args.Any(arg => arg is "--work-fps" or "--regional-watch-fps" or "--combat-fps"))
                throw new ArgumentException("采集帧率选项需要 --mode run。");
            // Each worker already runs capture, recognition and OCR concurrently. Don't spin up
            // a second CPU pool for tiny OpenCV regions on every frame of both instances.
            Cv2.SetNumThreads(1);
            bool familyEnabled = args.Contains("--family-abyss-enabled");
            if (familyEnabled && mode != "run" ||
                !familyEnabled && args.Any(arg => arg.StartsWith("--abyss-", StringComparison.Ordinal) &&
                    arg != "--abyss-enabled" && arg != "--abyss-progress-child"))
                throw new ArgumentException("家族深渊选项需要 --mode run --family-abyss-enabled。");
            int bountySquad = 0;
            if (mode == "run" && (!int.TryParse(Option("--bounty-squad") ?? "0", out bountySquad) || bountySquad is < 0 or > 20))
                throw new ArgumentException("悬赏小队编号必须在 0 到 20 之间，0 表示沿用当前小队。");
            if (mode is "run" or "hayabusa" or "hayabusa-debug" or "boss-profile" or "simulate")
                startup = new WorkerCommands(Emit);
            switch (mode)
            {
                case "activity-abi":
                    Emit("activity-abi", ActivityPlugins.HostId.ToString());
                    Emit("activity-ids", Activities.Ids);
                    break;
                case "verify-activity":
                    Activities.Verify(Required("--activity"), Required("--plugin"));
                    Emit("verification", true);
                    break;
                case "verify-activity-plugins":
                    Emit("verification", ActivityPluginReplay.Verify(Required("--first"), Required("--second"), Required("--incompatible"), Required("--mail")));
                    break;
                case "verify":
                    Emit("verification", await Simulation.Verify());
                    break;
                case "verify-output":
                    Emit("verification", ProtocolOutput.Verify());
                    break;
                case "verify-boss-profile":
                    var (bossStrategy, strategyVersion) = BossDodgeStrategy.Resolve(Option("--boss-strategy-version"), Option("--activity-directory"));
                    Emit("verification", await new BossDodgeReplay(bossStrategy).Verify(Option("--boss-profile"), strategyVersion));
                    break;
                case "verify-sdk-session":
                    SdkSessionVerification.Run(Required("--folder"), RequiredIndex(), args.Contains("--starting"), args.Contains("--cancel-start"));
                    break;
                case "verify-hayabusa":
                    if (args.Contains("--debug-hit-log"))
                        Emit("verification", HayabusaReplay.VerifyAsyncHitLog());
                    else if (args.Contains("--timed-touch"))
                        Emit("verification", await HayabusaTimedTouchReplay.Verify());
                    else if (Option("--hit-frame") is { } hitFrame)
                        Emit("verification", HayabusaReplay.VerifyHitLog(hitFrame, Required("--unhurt-frame"),
                            Number("--player-x", -1), Number("--player-y", -1)));
                    else if (Option("--slam-video") is { } slamVideo)
                        Emit("verification", HayabusaReplay.VerifySlamOpening(slamVideo, Option("--slam-frames"), Number("--slam-form", 1)));
                    else if (Option("--ninjutsu-hud") is { } ninjutsuHud)
                        Emit("verification", HayabusaReplay.VerifyNinjutsuHud(assets, ninjutsuHud, Required("--cooldown"), Option("--white-charge")));
                    else if (Option("--training-relay") is { } relayFrame)
                        Emit("verification", HayabusaReplay.VerifyFreeRelay(assets, relayFrame, Required("--settlement"), Option("--resumed-battle")));
                    else if (Option("--weapon-frames") is { } weaponFrames)
                        Emit("verification", HayabusaWeaponReplay.Verify(weaponFrames));
                    else if (Option("--rope-frame") is { } ropeFrame)
                        Emit("verification", HayabusaReplay.VerifyRope(ropeFrame, Number("--rope-y", -1), Number("--prior-rope-y", -1)));
                    else
                        Emit("verification", Option("--opening") is { } opening
                            ? await HayabusaReplay.VerifyTrial(assets, opening, Required("--next-opening"), Required("--settlement"))
                            : HayabusaReplay.Verify(assets, Option("--recording")));
                    break;
                case "verify-xumi-combat":
                    Emit("verification", XumiReplay.Verify(Required("--runs"), assets));
                    break;
                case "verify-activity-settlement":
                    Emit("verification", await ActivitySettlementReplay.Verify(Required("--activity"),
                        Option("--repository") ?? Environment.CurrentDirectory, assets));
                    break;
                case "verify-preset":
                    Emit("verification", await Simulation.VerifyPreset(Required("--before"), Required("--after"), assets));
                    break;
                case "verify-network":
                    Emit("verification", await Simulation.VerifyNetwork(Required("--before"), Required("--after"), assets));
                    break;
                case "verify-invite":
                    Emit("verification", await Simulation.VerifyInvite(Required("--home"), Required("--invite"), assets));
                    break;
                case "training-probe":
                    string folder = Required("--folder");
                    int index = RequiredIndex();
                    await using (var trainingOcr = new OcrQueue(assets))
                    using (var training = Activities.TrainingProbe.Factory(
                        assets, trainingOcr, stage => Emit("training", stage),
                        args.Contains("--measure-combat") ? result => Emit("combat-timing", result) : null,
                        stopAtSetup: args.Contains("--stop-at-setup")))
                    using (var modal = new PresetConfirmation(trainingOcr, training, systemAssets: assets, status: message => Emit("status", message)))
                    using (var source = new MuMuCapture(folder, index))
                        await Control(modal, source, new NativeTouchDevice(source),
                            completion: training.Completion, periodicMetrics: true, ocr: trainingOcr);
                    break;
                case "verify-monthly":
                    Emit("verification", await Simulation.VerifyMonthly(Required("--before"), Required("--after"), assets));
                    break;
                case "verify-free":
                    if (!Enum.TryParse(Required("--task"), true, out FreeDailyKind kind) || !Enum.IsDefined(kind))
                        throw new ArgumentException("验证任务须为 blessing、weapon 或 curse。");
                    Emit("verification", await Simulation.VerifyFree(Required("--before"), Required("--after"), assets, kind));
                    break;
                case "verify-limited":
                    Emit("verification", await Simulation.VerifyLimited(Required("--ten-day"), Required("--anniversary"), assets));
                    break;
                case "verify-house":
                    Emit("verification", await Simulation.VerifyHouse(Required("--before"), Required("--prompt"), Required("--after"), assets));
                    break;
                case "verify-friend-rice":
                    Emit("verification", await Simulation.VerifyFriendRice(Required("--inbox"), Required("--friends"), assets));
                    break;
                case "verify-pet":
                    Emit("verification", await Simulation.VerifyPet(Required("--before"), Required("--selected"), Required("--after"), assets));
                    break;
                case "verify-rank":
                    Emit("verification", await Simulation.VerifyRank(Required("--daily"), Required("--daily-done"),
                        Required("--weekly"), Required("--weekly-done"), assets));
                    break;
                case "verify-village":
                    Emit("verification", await Simulation.VerifyVillage(Required("--before"), assets, Option("--hall"),
                        args.Contains("--sweep"), Option("--locked-end")));
                    break;
                case "verify-shop":
                    Emit("verification", await Simulation.VerifyShop(Required("--before"), Required("--prompt"), assets,
                        Option("--scroll")));
                    break;
                case "verify-arena":
                    Emit("verification", Option("--reward") is { } arenaReward
                        ? await Simulation.VerifyArena(Required("--lobby"), arenaReward, assets)
                        : await Simulation.VerifyArenaCountdown(Required("--lobby"), Required("--menu"), Required("--home"), assets));
                    break;
                case "verify-quiz":
                    Emit("verification", await Simulation.VerifyQuiz(Required("--before"), Required("--after"), assets,
                        Option("--numeric-question"), Option("--numeric-feedback"), Option("--short-question")));
                    break;
                case "verify-bounty-battle":
                    Emit("verification", await Simulation.VerifyBountyBattle(Required("--ground"), Required("--rope"),
                        Required("--boss"), assets));
                    break;
                case "verify-daily-bounty":
                    Emit("verification", await Simulation.VerifyDailyBounty(Required("--hub"), Required("--tasks"),
                        Required("--board"), Required("--rank-board-model"), assets, Option("--expected-taps")));
                    break;
                case "hayabusa-attack-probe":
                    using (var attacks = await HayabusaObjectModel.OpenAttacks(assets, offlineCpu: args.Contains("--cpu")))
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    {
                        if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height)
                            throw new ArgumentException("隼白攻击识别需要 1280×720 画面。");
                        long now = Qpc.Now;
                        var hits = attacks.Detect(new(1, 1, now), image, rgba: false);
                        Emit("probe", new { attacks.Backend, attacks = hits });
                    }
                    break;
                case "intelligence-portrait-probe":
                    using (var portraits = await IntelligencePortraits.Open(assets, offlineCpu: args.Contains("--cpu")))
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    {
                        long now = Qpc.Now;
                        var matches = portraits.MatchBoardAndShop(new(1, 1, now), image, rgba: false);
                        Emit("probe", new
                        {
                            portraits.Backend, matches, milliseconds = System.Diagnostics.Stopwatch.GetElapsedTime(now).TotalMilliseconds
                        });
                    }
                    break;
                case "intelligence-screen-probe":
                    using (var portraits = await IntelligencePortraits.Open(assets, offlineCpu: args.Contains("--cpu")))
                    using (var reader = new GameScreenReader(assets, intelligence: true))
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    {
                        long now = Qpc.Now;
                        var screen = reader.ReadIntelligence(new(1, 1, now), image, portraits, rgba: false);
                        var plan = Option("--coins") is not null
                            ? IntelligenceStrategy.Choose(screen, Number("--coins", 0), IntelligenceStrategy.ReadCards(assets)) : null;
                        Emit("probe", new { portraits.Backend, screen, plan });
                    }
                    break;
                case "verify-intelligence":
                    Emit("verification", await Simulation.VerifyIntelligence(Required("--before"), assets,
                        Number("--expected-shop", -1)));
                    break;
                case "verify-family-abyss-battle":
                    Emit("verification", await FamilyAbyssBattleReplay.Verify(Option("--repository") ?? Environment.CurrentDirectory, assets));
                    break;
                case "verify-family-abyss-schedule":
                    Emit("verification", await FamilyAbyssScheduleReplay.Verify(Option("--abyss-progress-child")));
                    break;
                case "verify-abyss":
                    Emit("verification", await Simulation.VerifyAbyss(Required("--other"), Required("--preparation"),
                        Required("--rewards"), Required("--relay"), assets));
                    break;
                case "verify-xumi":
                    Emit("verification", await Simulation.VerifyXumi(Required("--tasks"), Required("--lobby"),
                        Required("--setup"), assets));
                    break;
                case "verify-weekend":
                    Emit("verification", await Simulation.VerifyWeekend(Required("--summary"), Required("--tasks"), assets,
                        Option("--weekend-model") ?? Path.Combine(assets, "weekend-matcher")));
                    break;
                case "xumi-screen-probe":
                    using (var vision = new XumiVision(assets))
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    using (var rgba = new Mat())
                    {
                        if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height)
                            throw new ArgumentException("须弥幻境回放需要 1280×720 画面。");
                        Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
                        Emit("probe", vision.Read(new(1, 1, Qpc.Now), rgba, hall: args.Contains("--hall")));
                    }
                    break;
                case "weekend-screen-probe":
                    using (var model = await WeekendModel.Open(Option("--weekend-model") ?? Path.Combine(assets, "weekend-matcher"),
                        offlineCpu: args.Contains("--cpu")))
                    using (var vision = new WeekendVision(assets, model))
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    using (var rgba = new Mat())
                    {
                        Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
                        var screen = vision.Read(new(1, 1, Qpc.Now), rgba);
                        Emit("probe", new { model.Backend, screen });
                    }
                    break;
                case "bounty-board-probe":
                    using (var model = await RankModel.Open(Option("--rank-board-model") ?? Path.Combine(assets, "rank-s-board.onnx"),
                        useGpu: !args.Contains("--cpu"), requireGpu: !args.Contains("--cpu"), batchSize: 6))
                    using (var reader = new GameScreenReader(assets, navigation: true, bountyBoard: true))
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    {
                        if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height)
                            throw new ArgumentException("悬赏列表回放需要 1280×720 画面。");
                        int frames = Number("--frames", 1);
                        if (frames is < 1 or > 1000)
                            throw new ArgumentOutOfRangeException(nameof(frames));
                        BountyBoard? board = null;
                        Timing timing = new();
                        bool reverse = args.Contains("--reverse");
                        for (int i = 1; i <= frames; i++)
                        {
                            long start = Qpc.Now;
                            board = reader.ReadBountyBoard(new(i, 1, start), image, model, reverse, rgba: false);
                            timing.Record(start, Qpc.Now);
                        }
                        Emit("probe", new { model.Backend, board, recognition = timing.Snapshot() });
                    }
                    break;
                case "simulate":
                    using (var policy = new Simulation(Number("--inference-delay", 0)))
                        await Control(policy, policy, NativeTouchDevice.Simulated(), startup: startup);
                    break;
                case "probe":
                    using (var source = new MuMuCapture(Required("--folder"), RequiredIndex()))
                        await Probe(source, assets);
                    break;
                case "screenshot":
                    Emit("screenshot", WorkerScreenshot.Capture(Required("--folder"), RequiredIndex()));
                    break;
                case "hayabusa":
                    await RunHayabusa(Required("--folder"), RequiredIndex(), assets, args.Contains("--observe-only"),
                        args.Contains("--hide-game-window"), startup!, args.Contains("--debug-hit-log"));
                    break;
                case "boss-profile":
                    await RunBossProfile(Required("--folder"), RequiredIndex(), assets, Required("--boss-profile"),
                        args.Contains("--observe-only"), startup!, args.Contains("--debug-hit-log"), args.Contains("--start-training"), Option("--boss-strategy-version"));
                    break;
                case "run":
                    var defaults = CaptureRates.Default;
                    var captureRates = new CaptureRates(CaptureFps("--work-fps", defaults.Work),
                        CaptureFps("--regional-watch-fps", defaults.RegionalWatch), CaptureFps("--combat-fps", defaults.Combat));
                    int taskOption = Array.IndexOf(args, "--daily-tasks");
                    string[] tasks = taskOption < 0 ? [] :
                        args.Skip(taskOption + 1).TakeWhile(arg => !arg.StartsWith("--", StringComparison.Ordinal))
                        .Distinct(StringComparer.Ordinal).ToArray();
                    if (tasks.Any(task => task is not ("monthly" or "limited" or "blessing" or "weapon" or "curse" or "house" or "friend_rice" or "pet_feed" or "rank" or "village" or "bounty_shop" or "daily_shop" or "arena_reward" or "landlady_quiz" or "bounty" or "bounty_s" or "battle_pass" or "workshop" or "regional_boss" or "mail" or "family_boss")))
                        throw new ArgumentException("每日任务名称无效。");
                    bool intelligence = args.Contains("--activity-enabled");
                    bool abyss = args.Contains("--abyss-enabled");
                    var familyAbyss = familyEnabled ? FamilyAbyssOptions.Parse(Option) : null;
                    bool familyWar = args.Contains("--family-war-enabled");
                    bool familyWarFill = args.Contains("--family-war-autofill");
                    bool familyBossHelp = args.Contains("--family-boss-help");
                    bool xumi = args.Contains("--xumi-enabled");
                    string? autoWeekend = Option("--weekend-rotation");
                    if (autoWeekend is not null && (Option("--weekend-mode") is not null ||
                        Option("--weekend-activity") is not null))
                        throw new ArgumentException("周末自动选择不能与指定活动或目标同时使用。");
                    var rotation = autoWeekend is null ? null : WeekendRotation.ParseOptions(autoWeekend);
                    bool weekend = args.Contains("--weekend-enabled") || rotation is not null;
                    bool hidden = args.Contains("--hide-game-window");
                    bool reverseRun = taskOption < 0 && !intelligence && !abyss && familyAbyss is null &&
                        !familyWar && !familyWarFill && !familyBossHelp && !weekend && !xumi;
                    int joinInterval = 30;
                    if ((reverseRun || tasks.Contains("regional_boss", StringComparer.Ordinal)) &&
                        (!int.TryParse(Option("--join-interval-ms") ?? "30", out joinInterval) ||
                            joinInterval is < 20 or > 1000))
                        throw new ArgumentException("加入队伍的间隔必须在 20 到 1000 毫秒之间。");
                    if (reverseRun)
                    {
                        await RunReverseBounty(Required("--folder"), RequiredIndex(), assets, hidden, joinInterval, startup!, bountySquad, captureRates);
                    }
                    else if (tasks.Length != 0 || intelligence || abyss || familyAbyss is not null || familyWar || familyWarFill || familyBossHelp || weekend || xumi)
                        await RunDaily(Required("--folder"), RequiredIndex(), assets, tasks, Option("--pet-feed-reward") ?? "exp",
                            Option("--bounty-grade") ?? "A", !args.Contains("--no-bounty-active-invite"),
                            !args.Contains("--no-bounty-passive-invite"), intelligence ? Option("--activity-mode") ?? "daily" : null,
                            abyss, familyAbyss, familyWar, familyWarFill, familyBossHelp, xumi,
                            weekend && rotation is null ? Option("--weekend-mode") ?? "daily" : null,
                            Option("--weekend-activity") ?? "multiplayer", rotation, hidden, startup!, bountySquad,
                            Option("--bounty-alt-name"), joinInterval, captureRates);
                    else
                        throw new ArgumentException("每日任务列表为空。");
                    break;
                case "confirm-preset":
                case "confirm-network":
                    await ConfirmCurrentDialog(Required("--folder"), RequiredIndex(), Required("--mode") == "confirm-network", assets);
                    break;
                case "monthly-probe":
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    using (var reader = new GameScreenReader(assets, monthly: true))
                    using (var bgra = new Mat())
                    {
                        GameScreen screen = reader.ReadBgr(new(1, 1, Qpc.Now), image);
                        if (screen.Scene is not (GameScene.MonthlySignIn or GameScene.DefaultPreset))
                        {
                            Emit("probe", new { screen });
                            break;
                        }
                        using var signInOcr = await OnnxOcr.Open(assets);
                        Cv2.CvtColor(image, bgra, ColorConversionCodes.BGR2BGRA);
                        using var signInInput = new Mat();
                        if (screen.Is(GameScene.MonthlySignIn))
                            MonthlySignIn.PrepareOcr(bgra, screen.SignInSidebar, signInInput);
                        Mat input = signInInput.Empty() ? bgra : signInInput;
                        byte[] bytes = GC.AllocateUninitializedArray<byte>(checked(input.Width * input.Height * 4));
                        Marshal.Copy(input.Data, bytes, 0, bytes.Length);
                        var text = signInOcr.Recognize(bytes, input.Width, input.Height);
                        var words = text.Words;
                        if (screen.Is(GameScene.DefaultPreset))
                            Emit("probe", new { screen, confirmDefaultPreset = PresetSwitch.ConfirmPoint(words) });
                        else
                            Emit("probe", new { screen, decision = MonthlySignIn.Evaluate(bgra, words, screen.SignInSidebar, reader) });
                    }
                    break;
                case "hayabusa-debug":
                    await RunHayabusa(Required("--folder"), RequiredIndex(), assets, observeOnly: true, hidden: false, startup!, args.Contains("--debug-hit-log"));
                    break;
                case "observe":
                    using (var player = args.Contains("--player") ? await HayabusaPlayer.Open(assets, false) : null)
                    using (var source = new MuMuCapture(Required("--folder"), RequiredIndex()))
                    using (var policy = new ObserveScreen(assets, player: player))
                    {
                        if (player is not null)
                            Emit("backend", player.Backend);
                        await Control(policy, source, new ObserveOnlyTouch(), () => policy.Current);
                    }
                    break;
                case "video-probe":
                    using (var player = args.Contains("--player")
                        ? await HayabusaPlayer.Open(assets, offlineCpu: args.Contains("--cpu")) : null)
                        await Video(Required("--video"), assets, player);
                    break;
                case "hayabusa-video":
                    using (var vision = await HayabusaVisionSession.LoadAsync(assets, offlineCpu: false))
                        await Video(Required("--video"), assets, vision.Player, preview: true, attacks: vision.Attacks);
                    break;
                case "rank-probe":
                    using (var model = await RankModel.Open(Path.Combine(assets, "rank-s.onnx"),
                        !args.Contains("--cpu"), args.Contains("--require-gpu")))
                    using (var gray = Cv2.ImRead(Required("--image"), ImreadModes.Grayscale))
                    {
                        long start = Qpc.Now;
                        float error = model.Error(new(1, 1, start), gray, Number("--x", 0), Number("--y", 0));
                        Emit("probe", new { model.Backend, error, rankS = error < .012 });
                    }
                    break;
                case "ocr-probe":
                    string? package = PackageIdentity();
                    if (package is null && args.Contains("--require-package-identity"))
                        throw new InvalidOperationException("Worker 未获得 Windows 包标识。");
                    using (var engine = await OnnxOcr.Open(assets))
                    using (var bgr = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    using (var bgra = new Mat())
                    {
                        if (bgr.Empty())
                            throw new InvalidDataException("无法读取 OCR 图片。");
                        Cv2.CvtColor(bgr, bgra, ColorConversionCodes.BGR2BGRA);
                        byte[] pixels = GC.AllocateUninitializedArray<byte>(checked(bgra.Width * bgra.Height * 4));
                        Marshal.Copy(bgra.Data, pixels, 0, pixels.Length);
                        var result = engine.Recognize(pixels, bgra.Width, bgra.Height);
                        if (args.Contains("--words"))
                            Emit("probe", new { package, backend = "OnnxOCR / CPU", text = result.Text, words = result.Words });
                        else
                            Emit("probe", new { package, backend = "OnnxOCR / CPU", text = result.Text });
                    }
                    break;
                case "verify-ocr":
                    Emit("verification", await OcrReplay.Verify(Required("--repository"), assets));
                    break;
                case "verify-ocr-idle":
                    Emit("verification", await OcrReplay.VerifyIdle(Required("--repository"), assets));
                    break;
                case "verify-regional-boss-progress":
                    Emit("verification", await RegionalBossProgressReplay.Verify(args));
                    break;
                case "verify-regional-boss":
                    Emit("verification", await RegionalBossReplay.Verify(Required("--repository"), assets));
                    break;
                case "verify-regional-boss-policy":
                    Emit("verification", args.Contains("--settlement-only")
                        ? await RegionalBossPolicyReplay.VerifySettlement(Required("--repository"), assets)
                        : await RegionalBossPolicyReplay.Verify(Required("--repository"), assets));
                    break;
                case "verify-regional-boss-scheduling":
                    Emit("verification", await RegionalBossSchedulingReplay.Verify());
                    break;
                case "verify-regional-boss-listening":
                    Emit("verification", await RegionalBossListeningReplay.Verify(Required("--repository"), assets));
                    break;
                case "verify-regional-boss-performance":
                    Emit("verification", await RegionalBossPerformanceReplay.Verify(Required("--repository"), assets,
                        Number("--fps", 30)));
                    break;
                case "verify-regional-watch":
                    Emit("verification", await RegionalWatchReplay.Verify(Required("--repository"), assets));
                    break;
                default:
                    throw new ArgumentException("未知 Worker 模式，可使用 --help 查看入口。");
            }
            return 0;
        }
        catch (OperationCanceledException) when (startup?.Stopping.IsCancellationRequested == true)
        {
            return 0;
        }
        catch (Exception error)
        {
            Emit("error", error.Message);
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { startup?.Dispose(); }

        string? Option(string name)
        {
            int index = Array.IndexOf(args, name);
            return index < 0 ? null : index + 1 < args.Length ? args[index + 1]
                : throw new ArgumentException($"缺少 {name} 的值。");
        }

        string Required(string name) => Option(name) ?? throw new ArgumentException($"缺少 {name}。");
        int Number(string name, int fallback) =>
            Option(name) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
        int CaptureFps(string name, int fallback) => Option(name) is not { } value ? fallback :
            int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fps) && fps is >= 1 and <= FrameLoop.FullRate
                ? fps : throw new ArgumentException($"{name} 必须为 1 到 {FrameLoop.FullRate} 的整数。");
        int RequiredIndex()
        {
            int index = int.Parse(Required("--index"), CultureInfo.InvariantCulture);
            return index >= 0 ? index : throw new ArgumentException("实例编号必须大于或等于零。");
        }
    }

    private static void Emit(string name, object value) => ProtocolOutput.Publish(name, value);

    private static async Task PrepareGame(string folder, int index, bool hidden, CancellationToken stop)
    {
        await new MuMuStartup(folder, index).Prepare(hidden, message => Emit("status", message), stop);
        Emit("window-ready", hidden);
    }

    private static string? PackageIdentity()
    {
        try
        {
            return Windows.ApplicationModel.Package.Current.Id.FullName;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static async Task Probe(MuMuCapture source, string assets)
    {
        using var policy = new ObserveScreen(assets, navigation: true);
        using var touch = new TouchLoop(new ObserveOnlyTouch());
        using var frames = new FrameLoop(source, policy, touch);
        GameScreen screen;
        try
        {
            screen = await policy.FirstFrame.WaitAsync(TimeSpan.FromSeconds(5));
        }
        catch (TimeoutException) when (frames.Fault is { } error)
        {
            throw new InvalidOperationException("帧处理失败。", error);
        }
        string page = screen.Scene switch
        {
            GameScene.NetworkError => "游戏网络异常",
            GameScene.Login => "游戏登录页",
            GameScene.Home => "游戏主页",
            GameScene.Hall => "集会所",
            GameScene.BountyBoard => "逆袭悬赏列表",
            GameScene.Battle => "战斗画面",
            GameScene.Settlement => "结算画面",
            GameScene.TeamRoom => "队伍房间",
            GameScene.TrainingSetup => "训练所",
            GameScene.DefaultPreset => "默认方案确认",
            _ => "其他或未识别画面"
        };
        await touch.Pause();
        Emit("probe", new { backend = "OpenCV", page, width = FrameLoop.Width, height = FrameLoop.Height, screen });
        Emit("finished", "");
    }

    private static async Task RunBossProfile(string folder, int index, string assets, string profilePath,
        bool observeOnly, WorkerCommands commands, bool debugHitLog, bool startTraining, string? expectedStrategy)
    {
        if (observeOnly && startTraining)
            throw new ArgumentException("--observe-only 不能与 --start-training 同时使用；开始训练会发送游戏输入。");
        var (strategy, version) = BossDodgeStrategy.Resolve(expectedStrategy);
        if (expectedStrategy is null)
            Emit("verification", await new BossDodgeReplay(strategy).Verify(profilePath, version));
        Emit("boss_strategy_version", version);
        commands.ThrowIfStopped();
        BossDodgeProfile profile = BossDodgeProfile.Load(profilePath);
        using var model = await BossOnsetModel.Open(profile, offlineCpu: false, commands.Stopping);
        using var vision = await HayabusaVisionSession.LoadAsync(assets, offlineCpu: false, commands.Stopping);
        Emit("backend", model.Backend);
        using var policy = strategy.CreatePolicy(assets, vision, model, profile, observeOnly,
            message => Emit("status", message), debugHitLog, strategy.CreateTimeline);
        commands.ThrowIfStopped();
        using var source = new MuMuCapture(folder, index, commands.Stopping, startupStatus: null);
        ITouchDevice device = observeOnly ? new ObserveOnlyTouch() : new NativeTouchDevice(source);
        try
        {
            if (startTraining)
            {
                await using var ocr = new OcrQueue(assets);
                using var training = Activities.TrainingProbe.Factory(
                    assets, ocr, stage => Emit("training", stage), battlePolicy: policy);
                using var modal = new PresetConfirmation(ocr, training, systemAssets: assets, status: message => Emit("status", message));
                await Control(modal, source, device, () => policy.Current,
                    Task.WhenAny(policy.Completion, training.Completion).Unwrap(), periodicMetrics: true,
                    ocr: ocr, startup: commands, reportActions: ReportDebug);
            }
            else
                await Control(policy, source, device, () => policy.Current, policy.Completion, periodicMetrics: true,
                    startup: commands, reportActions: ReportDebug);
        }
        finally
        {
            policy.CompleteHitLog();
            ReportDebug();
        }

        void ReportDebug()
        {
            policy.ReportDebug(value => Emit("boss_profile_timing", value));
            policy.ReportHits(value => Emit("hayabusa_hit", value));
            Emit("boss_profile", policy.Metrics());
        }
    }

    private static async Task RunHayabusa(string folder, int index, string assets, bool observeOnly, bool hidden,
        WorkerCommands commands, bool debugHitLog)
    {
        using var vision = await HayabusaVisionSession.LoadAsync(assets, offlineCpu: false, commands.Stopping);
        Emit("backend", vision.Attacks.Backend);
        using var trial = Activities.HayabusaTrial.Factory(
            assets, vision.Player, vision.Attacks, observeOnly,
            message => Emit("status", message), value => Emit("hayabusa_timing", value), debugHitLog);
        if (!observeOnly)
            await PrepareGame(folder, index, hidden, commands.Stopping);
        commands.ThrowIfStopped();
        using var source = new MuMuCapture(folder, index, commands.Stopping, observeOnly ? null : message => Emit("status", message));
        if (observeOnly)
        {
            await Control(trial, source, new ObserveOnlyTouch(), () => trial.Current, trial.Completion, periodicMetrics: true,
                startup: commands, reportActions: ReportActions);
            FlushHitLog();
            return;
        }
        await using var ocr = new OcrQueue(assets);
        using var preset = new PresetConfirmation(ocr, trial, systemAssets: assets, status: message => Emit("status", message));
        await Control(preset, source, new NativeTouchDevice(source), () => trial.Current,
            trial.Completion, periodicMetrics: true, ocr: ocr, startup: commands, reportActions: ReportActions);
        FlushHitLog();

        void FlushHitLog()
        {
            trial.CompleteHitLog();
            trial.ReportHits(hit => Emit("hayabusa_hit", hit));
        }

        void ReportActions()
        {
            trial.ReportActionCounts(counts => Emit("hayabusa_actions", counts));
            trial.ReportHits(hit => Emit("hayabusa_hit", hit));
        }
    }

    private static async Task RunReverseBounty(string folder, int index, string assets, bool hidden, int joinInterval,
        WorkerCommands commands, int bountySquad, CaptureRates captureRates)
    {
        commands.ThrowIfStopped();
        using var model = await RankModel.Open(Path.Combine(assets, "rank-s-board.onnx"), useGpu: true, requireGpu: true, batchSize: 6);
        using var vision = await HayabusaVisionSession.LoadAsync(assets, offlineCpu: false, commands.Stopping);
        await using var ocr = new OcrQueue(assets);
        var squadMemory = new BountySquadMemory();
        using var reverse = Activities.ReverseBounty.Factory(
            assets, model, vision.Player, vision.Attacks, joinInterval, () => Emit("kill", 1), ocr, bountySquad,
            message => Emit("status", message), squadMemory);
        Emit("backend", model.Backend);
        using var preset = new PresetConfirmation(ocr, reverse, systemAssets: assets, status: message => Emit("status", message),
            presetChanged: squadMemory.Forget, keepPreparedSquad: () => reverse.KeepPreparedSquad);
        await PrepareGame(folder, index, hidden, commands.Stopping);
        commands.ThrowIfStopped();
        using var source = new MuMuCapture(folder, index, commands.Stopping, message => Emit("status", message));
        await Control(preset, source, new NativeTouchDevice(source), periodicMetrics: true, ocr: ocr,
            startup: commands, captureRates: captureRates);
    }

    internal static bool AcceptsBountyInvitation(char grade, bool enabled, char regularGrade, string[] tasks) =>
        enabled && (grade == 'S' ? tasks.Contains("bounty_s", StringComparer.Ordinal) :
            grade == regularGrade && tasks.Contains("bounty", StringComparer.Ordinal));

    private static async Task RunDaily(string folder, int index, string assets, string[] tasks, string petReward,
        string bountyGrade, bool bountyActiveInvite, bool bountyPassiveInvite, string? activityMode,
        bool abyssEnabled, FamilyAbyssOptions? familyAbyss, bool familyWar, bool familyWarFill, bool familyBossHelp, bool xumiEnabled,
        string? weekendMode, string weekendActivity,
        IReadOnlyDictionary<string, string>? weekendRotation, bool hidden, WorkerCommands commands,
        int bountySquad, string? bountyAltName, int joinInterval, CaptureRates captureRates)
    {
        if (bountyGrade is not ("A" or "B" or "C" or "D"))
            throw new ArgumentException("每日普通悬赏等级必须为 A、B、C 或 D。");
        if (activityMode is not (null or "daily" or "continuous"))
            throw new ArgumentException("情报模拟战模式必须为 daily 或 continuous。");
        if (weekendMode is not (null or "daily" or "unlimited") &&
            (!int.TryParse(weekendMode, out int races) || races is < 4 or > 25))
            throw new ArgumentException("周末竞速模式必须为 daily、unlimited 或 4 到 25。");
        if (weekendActivity is not ("multiplayer" or "samescreen" or "oni"))
            throw new ArgumentException("周末活动必须为 multiplayer、samescreen 或 oni。");
        if (weekendActivity == "oni" && weekendMode is not (null or "daily"))
            throw new ArgumentException("讨伐鬼族仅支持 daily 模式。");
        commands.ThrowIfStopped();
        using WeekendModel? weekend = weekendMode is not null && weekendActivity != "oni"
            ? await WeekendModel.Open(Path.Combine(assets, "weekend-matcher"), offlineCpu: false) : null;
        commands.ThrowIfStopped();
        using IntelligencePortraits? intelligence = activityMode is not null
            ? await IntelligencePortraits.Open(assets, offlineCpu: false) : null;
        commands.ThrowIfStopped();
        using BountyBadgeMatcher? rankModel = tasks.Contains("bounty_s", StringComparer.Ordinal) ? new(assets) : null;
        commands.ThrowIfStopped();
        var progress = new DailyProgress(folder, index);
        var storedDeadline = tasks.Contains("house") || tasks.Contains("village")
            ? progress.ReadHouseDeadline(DateTimeOffset.UtcNow) : null;
        long houseDeadlineTicks = storedDeadline?.UtcTicks ?? 0;
        Emit("backend", weekend?.Backend ?? intelligence?.Backend ?? "OpenCV / OnnxOCR (CPU)");
        await using var ocr = new OcrQueue(assets, idleUnloadAfterMs: 20_000);
        bool waitsForA = bountyGrade == "A" && tasks.Contains("bounty", StringComparer.Ordinal);
        var rewardQuotas = new BountyRewardQuotas();
        var squadMemory = new BountySquadMemory();
        DateOnly? ordersUnavailable = null;
        bool receiveBounty = bountyPassiveInvite && (tasks.Contains("bounty", StringComparer.Ordinal) ||
            tasks.Contains("bounty_s", StringComparer.Ordinal));
        bool AcceptsInvite(BountyInvitation invite) =>
            AcceptsBountyInvitation(invite.Grade, bountyPassiveInvite, bountyGrade[0], tasks);
        using var navigation = new TaskMenuNavigation(assets, ocr, AcceptsInvite, message => Emit("status", message),
            squadMemory, bountySquadReady: () => bountySquad == 0 || squadMemory.Squad == bountySquad);
        using var daily = new DailySequence(message => Emit("status", message), navigation: navigation,
            stayOnline: tasks.Length > 0 || abyssEnabled || familyAbyss is not null || familyWar || familyWarFill || familyBossHelp ||
                xumiEnabled || activityMode == "daily" ||
                weekendMode == "daily" || weekendRotation?.Values.Contains("daily", StringComparer.Ordinal) == true,
            resumeFamilyBossInvitation: familyBossHelp ? () =>
            {
                var guest = Activities.FamilyBoss.For("family-boss-invite")(assets, ocr, true, message => Emit("status", message));
                return new(guest, guest, guest.Completion, () => { });
            } : null,
            invitationSquad: bountySquad, resumeInvitation: receiveBounty ? grade =>
            {
                var bounty = Activities.DailyBounty.For("bounty-invite")(assets, ocr, grade, rankModel, activeInvite: false,
                    passiveInvite: false, invitedMatch: true, status: message => Emit("status", message),
                    rewardQuotas: rewardQuotas);
                return new(bounty, bounty, bounty.Completion, () => { });
            } : null);
        if (familyAbyss is not null)
        {
            foreach (bool rewards in new[] { false, true })
            {
                string label = rewards ? "家族深渊领奖" : "家族深渊挑战";
                var opens = FamilyAbyssSchedule.Opening(DateTimeOffset.UtcNow, rewards);
                daily.Add(label, () =>
                {
                    var day = Today();
                    int completed = progress.ReadAbyssChallenges(day);
                    var activity = Activities.FamilyAbyssChallenge.For(rewards ? "family-abyss-rewards" : "family-abyss")(assets, ocr, familyAbyss, rewards,
                        message => Emit("status", message), () => completed,
                        id => completed = progress.ConfirmAbyssSettlement(day, id),
                        syncChallenges: count => completed = progress.ConfirmAbyssCount(day, count));
                    return new(activity, activity, activity.Completion, () => Emit("status", $"{label}已结束。"),
                        RecheckAt: () => FamilyAbyssSchedule.Opening(DateTimeOffset.UtcNow.AddDays(1), rewards));
                }, eligible: () => rewards ? FamilyAbyssSchedule.RewardsOpen(DateTimeOffset.UtcNow) :
                    FamilyAbyssSchedule.PreparationOpen(DateTimeOffset.UtcNow) || FamilyAbyssSchedule.BattleOpen(DateTimeOffset.UtcNow),
                    recheckAt: opens, squad: rewards ? 0 : familyAbyss.Squad);
            }
        }
        if (familyWar || familyWarFill)
        {
            daily.Add("家族战", () =>
            {
                var activity = Activities.FamilyWarActivity.Factory(assets, ocr, familyWar, familyWarFill, message => Emit("status", message));
                return new(activity, activity, activity.Completion, () => Emit("status", activity.CompletionStatus),
                    RecheckAt: () => FamilyWarSchedule.NextStart(DateTimeOffset.UtcNow));
            }, recheckAt: FamilyWarSchedule.ActiveOrNextStart(DateTimeOffset.UtcNow));
        }
        if (tasks.Contains("mail", StringComparer.Ordinal))
        {
            daily.Add("邮件奖励", () =>
            {
                var mailbox = Activities.MailboxRewards.Factory(assets);
                return new(mailbox, mailbox, mailbox.Completion, () => Emit("status", mailbox.CompletionStatus));
            });
        }
        if (tasks.Contains("monthly", StringComparer.Ordinal))
        {
            daily.Add("日签到", () =>
            {
                DateOnly day = Today();
                if (progress.ReadMonthlySignIns(day) is { } cached)
                    return Checked($"今日日签到已确认，本月累计 {cached} 次。");
                var monthly = Activities.MonthlySignIn.Factory(assets, ocr);
                return new(monthly, monthly, monthly.Completion, () =>
                {
                    if (monthly.Completion.Result.Count is { } count)
                    {
                        progress.ConfirmMonthlySignIns(day, count);
                        Emit("status", $"今日日签到已确认，本月累计 {count} 次。");
                    }
                });
            });
        }
        if (tasks.Contains("limited", StringComparer.Ordinal))
        {
            daily.Add("限时签到", () =>
            {
                DateOnly day = Today();
                if (progress.ReadLimitedSignIn(day))
                    return Checked("今日限时签到已确认。");
                var signIn = Activities.LimitedSignIn.Factory(assets, ocr);
                return new(signIn, signIn, signIn.Completion, () =>
                {
                    if (signIn.Completion.Result is { AnniversaryChecked: true, TenDayChecked: true })
                    {
                        progress.ConfirmLimitedSignIn(day);
                        Emit("status", "今日限时签到已确认。");
                    }
                    else
                        Emit("status", "十日签到已检查，本轮主页未显示三千日答谢礼入口。");
                });
            });
        }
        foreach (var (kind, id, label) in new[]
        {
            (FreeDailyKind.Blessing, "blessing", "家族免费祈福"),
            (FreeDailyKind.Weapon, "weapon", "免费武器"),
            (FreeDailyKind.Curse, "curse", "免费咒印")
        })
        {
            if (!tasks.Contains(id, StringComparer.Ordinal))
                continue;
            daily.Add(label, () =>
            {
                DateOnly day = Today();
                if (progress.ReadFreeAttempt(day, kind))
                    return Checked($"今日{label}已确认。");
                var attempt = Activities.FreeDailyAttempt.For(id)(assets, ocr, kind);
                return new(attempt, attempt, attempt.Completion, () =>
                {
                    progress.ConfirmFreeAttempt(day, kind);
                    Emit("status", $"今日{label}已确认。");
                });
            });
        }
        foreach (string id in new[] { "bounty_shop", "daily_shop" })
        {
            if (!tasks.Contains(id, StringComparer.Ordinal))
                continue;
            bool bounty = id == "bounty_shop";
            daily.Add(bounty ? "悬赏商店" : "每日商店", () =>
            {
                var shop = Activities.CoinShop.For(id)(assets, ocr, bounty);
                return new(shop, shop, shop.Completion, () => Emit("status", bounty ? "悬赏商店忍币奖册已检查。" :
                    "每日商店忍币商品已检查。"));
            });
        }
        if (tasks.Contains("house", StringComparer.Ordinal))
        {
            if (storedDeadline is { } cached)
                Emit("status", cached <= DateTimeOffset.UtcNow ? "小屋修炼已到期，将优先检查领取和续练。" :
                    $"小屋修炼预计于 {cached.ToLocalTime():g} 结束。");
            daily.Add("小屋修炼", () =>
            {
                var house = Activities.HouseTraining.Factory(assets, ocr);
                return new(house, house, house.Completion, () =>
                {
                    var finishes = house.Completion.Result;
                    progress.ConfirmHouseDeadline(finishes);
                    Interlocked.Exchange(ref houseDeadlineTicks, finishes.UtcTicks);
                    Emit("status", $"小屋修炼预计于 {finishes.ToLocalTime():g} 结束。");
                }, RecheckAt: () => house.Completion.Result);
            }, recheckAt: storedDeadline);
        }
        foreach (var (id, grade) in new[] { ("bounty", bountyGrade[0]), ("bounty_s", 'S') })
        {
            if (!tasks.Contains(id, StringComparer.Ordinal))
                continue;
            daily.Add($"{grade}级悬赏", () =>
            {
                var bounty = Activities.DailyBounty.For(id)(assets, ocr, grade, rankModel, bountyActiveInvite, bountyPassiveInvite,
                    quotaExhausted: grade == 'S' ? () => ordersUnavailable = Today() : null,
                    giveOrdersPriority: grade == 'A' && rankModel is not null
                        ? () => ordersUnavailable != Today() && !rewardQuotas.IsExhausted('S', Today()) : null,
                    regularHandlesSocial: grade == 'S' && tasks.Contains("bounty", StringComparer.Ordinal),
                    status: message => Emit("status", message), rewardQuotas: rewardQuotas, altName: bountyAltName);
                return new(bounty, bounty, bounty.Completion, () => Emit("status", bounty.CompletionMessage));
            }, eligible: grade == 'S' ? () => !waitsForA || rewardQuotas.IsExhausted('A', Today()) : null,
                highPriority: grade is 'A' or 'S', squad: bountySquad);
        }
        if (tasks.Contains("friend_rice", StringComparer.Ordinal))
        {
            daily.Add("好友饭团", () =>
            {
                var friends = Activities.FriendRice.Factory(assets, ocr, progress, Today());
                return new(friends, friends, friends.Completion, () => Emit("status", "好友饭团已检查。"));
            });
        }
        if (tasks.Contains("village", StringComparer.Ordinal))
        {
            daily.Add("忍村试炼", () =>
            {
                var village = Activities.VillageSweep.Factory(assets, ocr, HouseDeadline);
                return new(village, village, village.Completion, () => Emit("status", village.CompletionStatus));
            });
        }
        if (tasks.Contains("rank", StringComparer.Ordinal))
        {
            daily.Add("忍阶奖励", () =>
            {
                DateOnly day = Today();
                if (progress.ReadRankRewards(day))
                    return Checked("今日忍阶奖励已确认。");
                var rank = Activities.RankRewards.Factory(assets, ocr);
                return new(rank, rank, rank.Completion, () =>
                {
                    progress.ConfirmRankRewards(day);
                    Emit("status", "忍阶每日奖励与每周道具已确认。");
                });
            });
        }
        if (tasks.Contains("pet_feed", StringComparer.Ordinal))
        {
            daily.Add("通灵兽巡逻", () =>
            {
                DateOnly day = Today();
                int used = progress.ReadPetMaterialsUsed(day);
                var pet = Activities.PetPatrol.Factory(assets, ocr, petReward, PetPatrol.DailyLimit - used);
                return new(pet, pet, pet.Completion, () =>
                {
                    if (pet.UsedMaterials > 0)
                        progress.ConfirmPetMaterialsUsed(day, used + pet.UsedMaterials);
                    Emit("status", pet.CompletionStatus);
                }, RecheckAt: () => pet.RecheckAt);
            });
        }
        if (tasks.Contains("arena_reward", StringComparer.Ordinal))
        {
            daily.Add("竞技场结算", () =>
            {
                var arena = Activities.ArenaRewards.Factory(assets, ocr);
                return new(arena, arena, arena.Completion, () => Emit("status", "竞技场结算奖励已检查。"));
            });
        }
        if (tasks.Contains("landlady_quiz", StringComparer.Ordinal))
        {
            daily.Add("老板娘问答", () =>
            {
                var quiz = Activities.LandladyQuiz.Factory(assets, ocr, progress);
                return new(quiz, quiz, quiz.Completion, () => Emit("status", "老板娘今日问答已确认完成。"));
            });
        }
        if (abyssEnabled)
        {
            daily.Add("深渊备战", () =>
            {
                var abyss = Activities.AbyssPreparation.Factory(assets, ocr);
                return new(abyss, abyss, abyss.Completion, () => Emit("status", abyss.NeedsRetry
                    ? "深渊备战连续三局后仍有未领目标，保留进度，5 分钟后复查。"
                    : "三个深渊备战副本的奖励已确认领取。"), RecheckAt: () => abyss.NeedsRetry
                    ? DateTimeOffset.UtcNow.AddMinutes(5) : null);
            });
        }
        if (xumiEnabled)
        {
            daily.Add("须弥幻境", () =>
            {
                var xumi = Activities.XumiTrials.Factory(assets, ocr);
                return new(xumi, xumi, xumi.Completion, () => Emit("status", "须弥幻境四项每日奖励已确认领取。"));
            }, eligible: () => XumiTrials.IsOpen(DateTimeOffset.UtcNow));
        }
        if (weekendRotation is not null)
        {
            var matches = new WeekendMatchProgress();
            daily.Add("周末活动", () =>
            {
                var rotation = Activities.WeekendRotation.Factory(assets, ocr, weekendRotation, StartWeekend,
                    message => Emit("status", message));
                return new(rotation, rotation, rotation.Completion, rotation.Save, () => rotation.RecheckAt);
            }, eligible: () => WeekendRotation.IsOpen(DateTimeOffset.UtcNow));

            async Task<DailySequence.Entry> StartWeekend(string active, string goal)
            {
                if (active == "oni")
                {
                    var oni = Activities.WeekendOni.Factory(assets, ocr, bountySquad, message => Emit("status", message),
                        () => Emit("kill", 1), regionRecruit: true, squadMemory: squadMemory);
                    return new(oni, oni, oni.Completion, () => Emit("status", "讨伐鬼族 1–3 星已完成。"));
                }
                var model = await WeekendModel.Open(Path.Combine(assets, "weekend-matcher"), offlineCpu: false);
                try
                {
                    var race = Activities.WeekendRace.For(active)(assets, ocr, model, active, goal, matches,
                        matchFinished: () => Emit("kill", 1), ownsModel: true);
                    Emit("backend", model.Backend);
                    return new(race, race, race.Completion, () => Emit("status", "周末竞速目标已确认。"));
                }
                catch { model.Dispose(); throw; }
            }
        }
        else if (weekendMode is not null && weekendActivity == "oni")
        {
            daily.Add("讨伐鬼族", () =>
            {
                var oni = Activities.WeekendOni.Factory(assets, ocr, bountySquad, message => Emit("status", message),
                    () => Emit("kill", 1), regionRecruit: true, squadMemory: squadMemory);
                return new(oni, oni, oni.Completion, () => Emit("status", "讨伐鬼族 1–3 星已完成。"));
            }, eligible: () => WeekendOni.IsOpen(DateTimeOffset.UtcNow));
        }
        else if (weekend is not null)
        {
            var matches = new WeekendMatchProgress();
            daily.Add("周末竞速", () =>
            {
                var race = Activities.WeekendRace.For(weekendActivity)(assets, ocr, weekend, weekendActivity, weekendMode!, matches,
                    matchFinished: () => Emit("kill", 1));
                return new(race, race, race.Completion, () => Emit("status", "周末竞速目标已确认。"));
            }, eligible: () => WeekendRace.IsOpen(DateTimeOffset.UtcNow), checkDailyBeforeOpening: true);
        }
        if (intelligence is not null)
        {
            daily.Add("情报模拟战", () =>
            {
                var activity = Activities.IntelligenceActivity.Factory(assets, ocr, intelligence, continuous: activityMode == "continuous",
                    matchFinished: () => Emit("kill", 1));
                return new(activity, activity, activity.Completion, () => Emit("status", "情报模拟战三项日常奖励已确认领取。"));
            }, eligible: () => IntelligenceActivity.MatchingOpen(DateTimeOffset.UtcNow), checkDailyBeforeOpening: true);
        }
        if (tasks.Contains("battle_pass", StringComparer.Ordinal))
        {
            daily.Add("战令奖励", () =>
            {
                var pass = Activities.BattlePassRewards.Factory(assets, ocr);
                return new(pass, pass, pass.Completion, () => Emit("status", pass.CompletionStatus));
            });
        }
        if (tasks.Contains("workshop", StringComparer.Ordinal))
        {
            daily.Add("创意工坊周任务", () =>
            {
                var workshop = Activities.CreativeWorkshop.Factory(assets, ocr, message => Emit("status", message), progress);
                return new(workshop, workshop, workshop.Completion,
                    () => Emit("status", workshop.CompletionStatus),
                    RecheckAt: () => CreativeWorkshop.NextWeek(DateTimeOffset.UtcNow));
            });
        }
        if (tasks.Contains("regional_boss", StringComparer.Ordinal))
        {
            var startedDay = Today();
            bool alreadyAtCap = progress.ReadRegionalBossWins(startedDay) >= DailyProgress.RegionalBossDailyLimit;
            daily.Add("地区首领", () =>
            {
                if (progress.ReadRegionalBossWins(Today()) >= 10)
                    return Checked("今日地区首领已成功结算 10 次。");
                var regional = Activities.RegionalBoss.Factory(assets, progress,
                    message => Emit("status", message), joinInterval: joinInterval);
                return new(regional, regional, regional.Completion, () =>
                    Emit("status", "今日地区首领已成功结算 10 次。"));
            }, extras: true, eligible: () => !alreadyAtCap || Today() != startedDay,
                afterOtherTasks: true, squad: bountySquad);
        }
        if (tasks.Contains("family_boss", StringComparer.Ordinal))
        {
            daily.Add("家族首领", () =>
            {
                var boss = Activities.FamilyBoss.For("family-boss")(assets, ocr, false, message => Emit("status", message));
                return new(boss, boss, boss.Completion, () => { },
                    RecheckAt: () => boss.WeeklyRecheckAt ?? DateTimeOffset.UtcNow + FamilyBoss.RetryInterval);
            }, extras: true);
        }
        if (!daily.Empty)
        {
            using var preset = new PresetConfirmation(ocr, daily, systemAssets: assets, status: message => Emit("status", message),
                presetChanged: squadMemory.Forget, keepPreparedSquad: () => daily.KeepPreparedSquad);
            await PrepareGame(folder, index, hidden, commands.Stopping);
            commands.ThrowIfStopped();
            using var source = new MuMuCapture(folder, index, commands.Stopping, message => Emit("status", message));
            await Control(preset, source, new NativeTouchDevice(source), completion: daily.Completion,
                periodicMetrics: true, ocr: ocr, startup: commands, captureRates: captureRates);
        }
        commands.ThrowIfStopped();
        commands.ReportStopped();
        Emit("finished", "");

        DateTimeOffset? HouseDeadline()
        {
            long ticks = Interlocked.Read(ref houseDeadlineTicks);
            return ticks > 0 ? new DateTimeOffset(ticks, TimeSpan.Zero) : null;
        }

        static DateOnly Today() => DailyProgress.GameDay(DateTimeOffset.UtcNow);
        static DailySequence.Entry? Checked(string message)
        {
            Emit("status", message);
            return null;
        }
    }

    private static async Task ConfirmCurrentDialog(string folder, int index, bool network, string assets)
    {
        await using var ocr = new OcrQueue(assets);
        using var policy = new PresetConfirmation(ocr, networkOnly: network);
        using var source = new MuMuCapture(folder, index);
        await Control(policy, source, new NativeTouchDevice(source), completion: policy.Completion, ocr: ocr);
        if (policy.Completion.IsCompletedSuccessfully)
            Emit(network ? "network" : "preset", new { confirmed = await policy.Completion });
    }

    private static async Task Control(IFramePolicy policy, IFrameSource source, ITouchDevice device,
        Func<GameScreen?>? observe = null, Task? completion = null, bool periodicMetrics = false, OcrQueue? ocr = null,
        WorkerCommands? startup = null, Action? reportActions = null, CaptureRates? captureRates = null)
    {
        using var localCommands = startup is null ? new WorkerCommands(Emit) : null;
        var commands = startup ?? localCommands!;
        if (commands.Stopping.IsCancellationRequested) return;
        using var touch = new TouchLoop(device);
        await touch.Initialized;
        await touch.Pause();
        if (commands.Stopping.IsCancellationRequested) return;
        var frames = new FrameLoop(source, policy, touch, captureRates);
        using var snapshots = new CancellationTokenSource();
        Task? snapshot = null;
        bool paused = true;
        long nextReport = Qpc.Now + Qpc.Milliseconds(1000);
        try
        {
            commands.Activate(Handle);
            while (!commands.Stopping.IsCancellationRequested)
            {
                CheckFault();
                if (completion?.IsCompleted == true)
                {
                    await completion;
                    return;
                }
                if (periodicMetrics && Qpc.Now >= nextReport)
                {
                    ReportMetrics();
                    nextReport = Qpc.Now + Qpc.Milliseconds(1000);
                }
                await Task.Delay(100);
            }
            commands.ThrowIfStopped();
        }
        catch (OperationCanceledException) when (commands.Stopping.IsCancellationRequested)
        {
        }
        finally
        {
            try
            {
                commands.Detach();
                snapshots.Cancel();
                await touch.Pause();
                if (snapshot is not null)
                    await snapshot;
            }
            finally
            {
                frames.Dispose();
            }
            if (periodicMetrics)
                ReportMetrics();
        }

        void ReportMetrics()
        {
            Emit("metrics", frames.Metrics(ocr?.Metrics()));
            reportActions?.Invoke();
        }

        void Handle(string command)
        {
            switch (command)
            {
                case "pause":
                case "stop":
                    touch.Pause().GetAwaiter().GetResult();
                    paused = true;
                    reportActions?.Invoke();
                    if (command == "pause") Emit("state", "paused");
                    break;
                case "resume":
                    if (touch.Resume())
                    {
                        paused = false;
                        Emit("state", "running");
                    }
                    break;
                case "status":
                    Emit("status", new { state = paused ? "paused" : "running", screen = observe?.Invoke() });
                    break;
                case "metrics":
                    ReportMetrics();
                    break;
                case "screenshot" when !paused && (snapshot is null || snapshot.IsCompleted):
                    snapshot = Task.Run(SaveScreenshot);
                    break;
                case "screenshot":
                    Emit("command_error", "暂停时或上一张截图未完成时无法截图。");
                    break;
                default:
                    Emit("command_error", "当前模式不支持该命令。");
                    break;
            }
        }

        async Task SaveScreenshot()
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(snapshots.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                byte[] pixels = await frames.Snapshot(timeout.Token);
                if (!snapshots.IsCancellationRequested)
                    Emit("screenshot", WorkerScreenshot.Encode(pixels));
            }
            catch (OperationCanceledException)
            {
                if (!snapshots.IsCancellationRequested)
                    Emit("command_error", "等待新截图超时。");
            }
        }

        void CheckFault()
        {
            if (frames.Fault is { } error)
                throw new InvalidOperationException("帧处理失败。", error);
            if (touch.Fault is { } touchError)
                throw new InvalidOperationException("触控执行失败。", touchError);
        }
    }

    private static async Task Video(string path, string assets, HayabusaPlayer? player, bool preview = false,
        HayabusaObjectModel? attacks = null)
    {
        using var video = new VideoCapture(path);
        if (!video.IsOpened())
            throw new InvalidOperationException("无法打开离线视频。");
        using var reader = new GameScreenReader(assets, player: player, attacks: attacks);
        using var pixels = new Mat();
        long frameCount = (long)video.FrameCount;
        double fps = video.Fps;
        if (preview)
            Emit("video_info", new { fps, total_frames = frameCount, duration = frameCount / fps, path, backend = player?.Backend });
        else
            Emit("video_ready", new { frames = frameCount, fps, backend = player?.Backend });
        int previous = -1;
        long generation = 1;
        while (await Console.In.ReadLineAsync() is { } line)
        {
            using var message = JsonDocument.Parse(line);
            JsonElement root = message.RootElement;
            if (root.GetProperty("command").GetString() is "stop" or "exit")
                return;
            int frame = root.GetProperty("frame").GetInt32();
            JsonElement? request = root.TryGetProperty("request_id", out var id) ? id : null;
            bool sequential = frame == previous + 1;
            if (frame < 0 || frame >= frameCount ||
                (!sequential && !video.Set(VideoCaptureProperties.PosFrames, frame)) || !video.Read(pixels))
            {
                previous = -2;
                if (preview)
                    Emit("video_error", new { request_id = request, message = "无法读取所选视频帧。" });
                else
                    Emit("command_error", "无法读取所选视频帧。");
                continue;
            }
            if (!sequential)
            {
                generation++;
                player?.Reset();
                attacks?.Reset();
            }
            previous = frame;
            long timestamp = fps > 0 ? (long)(frame * System.Diagnostics.Stopwatch.Frequency / fps) : Qpc.Now;
            long started = Qpc.Now;
            var screen = reader.ReadBgr(new(frame + 1L, generation, timestamp), pixels);
            if (preview)
            {
                double analysis = System.Diagnostics.Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                if (screen.Attacks is { } detected)
                    foreach (var attack in detected)
                    {
                        var body = attack.Body;
                        Point leftTop = new((int)body.Left, (int)body.Top);
                        Cv2.Rectangle(pixels, leftTop, new((int)body.Right, (int)body.Bottom), new Scalar(80, 180, 255), 2);
                        Cv2.PutText(pixels, attack.Kind, new(leftTop.X, Math.Max(15, leftTop.Y - 4)),
                            HersheyFonts.HersheySimplex, .5, new Scalar(80, 180, 255), 1);
                    }
                Cv2.ImEncode(".jpg", pixels, out byte[] jpeg);
                Emit("video_frame", new
                {
                    frame, request_id = request, seconds = frame / fps, jpeg_base64 = Convert.ToBase64String(jpeg),
                    screen, analysis_ms = analysis, resynced = !sequential
                });
            }
            else
                Emit("video_frame", new { frame, requestId = request, screen });
        }
    }

    private sealed class ObserveOnlyTouch : ITouchDevice
    {
        public bool TryDown(int finger, int x, int y, long deadline, out long started) =>
            throw new InvalidOperationException("Probe cannot send input.");
        public void Up(int finger) => throw new InvalidOperationException("Probe cannot send input.");
    }

    private sealed class ObserveScreen(string assets, bool navigation = false, HayabusaPlayer? player = null,
        HayabusaObjectModel? attacks = null)
        : IFramePolicy, IDisposable
    {
        private readonly GameScreenReader reader = new(assets, navigation, player, attacks: attacks);
        private readonly Mat rgba = new();
        private GameScreen? screen;
        private readonly object gate = new();
        private readonly TaskCompletionSource<GameScreen> first = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<GameScreen> FirstFrame => first.Task;

        public GameScreen? Current
        {
            get { lock (gate) return screen; }
        }

        public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
        {
            GameScreen result = reader.ReadMuMu(stamp, pixels, rgba);
            if (navigation && result.Is(GameScene.Unknown) && reader.LeavePracticeResult(rgba) is { } back)
                result = new(stamp, GameScene.Settlement, Back: back);
            lock (gate)
                screen = result;
            if (!first.Task.IsCompleted)
                first.TrySetResult(result);
        }

        public void Decide(FrameStamp stamp, TouchLoop touch) { }

        public void Dispose()
        {
            rgba.Dispose();
            reader.Dispose();
        }
    }
}
