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
                Emit("help", new[]
                {
                    "simulate", "probe", "screenshot", "observe", "hayabusa", "video-probe", "rank-probe", "ocr-probe",
                    "run", "monthly-probe", "confirm-preset", "confirm-network", "hayabusa-debug", "hayabusa-video",
                    "bounty-board-probe", "hayabusa-attack-probe", "intelligence-portrait-probe",
                    "intelligence-screen-probe", "xumi-screen-probe", "weekend-screen-probe", "warm-snow-screen-probe", "boss-profile",
                    "verify-boss-profile", "activity-abi", "verify-activity", "training-probe", "incident-replay"
                });
                return 0;
            }
            string assets = Option("--assets") ?? Path.Combine(AppContext.BaseDirectory, "assets");
            string mode = Required("--mode");
            bool startTraining = args.Contains("--start-training");
            bool survivalTraining = args.Contains("--survival-training");
            bool learnedPolicy = args.Contains("--learned-policy");
            bool policyNinjutsu = args.Contains("--policy-ninjutsu");
            bool retryUnspentWeapon = args.Contains("--retry-unspent-weapon");
            bool requireHighest = args.Contains("--require-highest-training");
            if (policyNinjutsu && !learnedPolicy)
                throw new ArgumentException("--policy-ninjutsu 需要 --learned-policy。");
            if (retryUnspentWeapon && !learnedPolicy)
                throw new ArgumentException("--retry-unspent-weapon 需要 --learned-policy。");
            if (requireHighest && (mode != "hayabusa" || !startTraining))
                throw new ArgumentException("--require-highest-training 需要 --mode hayabusa --start-training。");
            if (learnedPolicy && (!survivalTraining || args.Contains("--observe-only")))
                throw new ArgumentException("--learned-policy 需要可操作的隼白生存训练。");
            if (survivalTraining && (mode != "hayabusa" || !startTraining))
                throw new ArgumentException("--survival-training 需要 --mode hayabusa --start-training。");
            if (startTraining && mode is not ("hayabusa" or "boss-profile"))
                throw new ArgumentException("--start-training 需要 --mode hayabusa 或 --mode boss-profile。");
            if (startTraining && args.Contains("--observe-only"))
                throw new ArgumentException("--observe-only 不能与 --start-training 同时使用；开始训练会发送游戏输入。");
            if (mode != "run" && args.Any(arg => arg is "--work-fps" or "--regional-watch-fps" or "--combat-fps"))
                throw new ArgumentException("采集帧率选项需要 --mode run。");
            bool autoReconnect = !args.Contains("--no-auto-reconnect");
            if (!autoReconnect && mode != "run")
                throw new ArgumentException("--no-auto-reconnect 需要 --mode run。");
            bool reverseBounty = args.Contains("--reverse-bounty-enabled");
            if (reverseBounty && mode != "run")
                throw new ArgumentException("逆袭悬赏需要 --mode run。");
            // Each worker already runs capture, recognition and OCR concurrently. Don't spin up
            // a second CPU pool for tiny OpenCV regions on every frame of both instances.
            Cv2.SetNumThreads(1);
            bool familyEnabled = args.Contains("--family-abyss-enabled");
            if (familyEnabled && mode != "run" ||
                !familyEnabled && args.Any(arg => arg.StartsWith("--abyss-", StringComparison.Ordinal) &&
                    arg != "--abyss-enabled"))
                throw new ArgumentException("家族深渊选项需要 --mode run --family-abyss-enabled。");
            int bountySquad = 0;
            if (mode == "run" && (!int.TryParse(Option("--bounty-squad") ?? "0", out bountySquad) || bountySquad is < 0 or > 20))
                throw new ArgumentException("悬赏小队编号必须在 0 到 20 之间，0 表示沿用当前小队。");
            int? snowMultiplayerSquad = null;
            if (args.Contains("--warm-snow-multi-squad"))
            {
                if (mode != "run" || !int.TryParse(Required("--warm-snow-multi-squad"), out int selectedSnowSquad) ||
                    selectedSnowSquad is < 0 or > 20)
                    throw new ArgumentException("雪落多人小队需要 --mode run，编号 0 到 20，0 表示沿用当前小队。");
                snowMultiplayerSquad = selectedSnowSquad;
            }
            if (mode != "run" && args.Contains("--weekend-squad"))
                throw new ArgumentException("周末小队需要 --mode run。");
            if (mode is "run" or "hayabusa" or "hayabusa-debug" or "boss-profile" or "simulate")
                startup = new WorkerCommands(Emit);
            switch (mode)
            {
                case "activity-abi":
                    Emit("activity-abi", ActivityPlugins.HostId.ToString());
                    Emit("activity-ids", Activities.Ids);
                    Emit("activity-layout", "mvid-v1");
                    break;
                case "incident-replay":
                    var replay = IncidentReplay.Check(Required("--case"), assets, Option("--expect"));
                    Emit("incident-replay", replay);
                    if (!replay.Passed) return 1;
                    break;
                case "verify-activity":
                    Activities.Verify(Required("--activity"), Required("--plugin"));
                    Emit("verification", true);
                    break;
                case "verify-boss-profile":
                    var (bossStrategy, strategyVersion) = BossDodgeStrategy.Resolve(Option("--boss-strategy-version"), Option("--activity-directory"));
                    Emit("verification", await new BossDodgeReplay(bossStrategy).Verify(Option("--boss-profile"), strategyVersion));
                    break;
                case "training-probe" when args.Contains("--shared-combat"):
                    {
                        string trainingFolder = Required("--folder");
                        int trainingIndex = RequiredIndex();
                        using var practice = new BattleKernelProbe(assets, action => Emit("training", action),
                            args.Contains("--cast-when-ready") ? SkillStart.AsSoonAsReady : SkillStart.AfterBossAppears,
                            Option("--combat-scene-mod"));
                        using var source = await new MuMuStartup(trainingFolder, trainingIndex).OpenCapture();
                        await Control(practice, source, new NativeTouchDevice(source), completion: practice.Completion,
                            periodicMetrics: true, captureRates: new CaptureRates(1, 20, 10));
                        break;
                    }
                case "training-probe":
                    string folder = Required("--folder");
                    int index = RequiredIndex();
                    await using (var trainingOcr = new OcrQueue(assets))
                    using (var training = Activities.TrainingProbe.Factory(
                        assets, trainingOcr, stage => Emit("training", stage),
                        args.Contains("--measure-combat") ? result => Emit("combat-timing", result) : null,
                        stopAtSetup: args.Contains("--stop-at-setup")))
                    using (var modal = new PresetConfirmation(trainingOcr, training, systemAssets: assets, status: message => Emit("status", message)))
                    using (var source = await new MuMuStartup(folder, index).OpenCapture())
                        await Control(modal, source, new NativeTouchDevice(source),
                            completion: training.Completion, periodicMetrics: true, ocr: trainingOcr);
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
                case "warm-snow-screen-probe":
                    using (var combat = new WarmSnowCombat(assets))
                    using (var reader = new GameScreenReader(assets, navigation: true, warmSnow: true))
                    using (var image = Cv2.ImRead(Required("--image"), ImreadModes.Color))
                    using (var rgba = new Mat())
                    {
                        if (image.Width != FrameLoop.Width || image.Height != FrameLoop.Height)
                            throw new ArgumentException("雪落忍界回放需要 1280×720 画面。");
                        Cv2.CvtColor(image, rgba, ColorConversionCodes.BGR2RGBA);
                        var observed = reader.ReadWarmSnowDaily(rgba);
                        var battle = observed.Panel == WarmSnowPanel.Unknown ? reader.ReadWarmSnowBattle(rgba) : null;
                        var skill = battle is { } controls ? combat.Read(rgba, controls) : default;
                        Emit("probe", new { panel = observed.Panel.ToString(), observed.Next, observed.Close, observed.Relics, observed.Monsters,
                            observed.ClaimRelics, observed.ClaimMonsters, observed.RelicsClaimed, observed.MonstersClaimed, battle, ninjutsu = skill.Ready, followUp = skill.FollowUp });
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
                    using (var model = new BountyBadgeMatcher(assets))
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
                        Emit("probe", new { backend = "OpenCV", board, recognition = timing.Snapshot() });
                    }
                    break;
                case "simulate":
                    using (var policy = new SimulatedFrames(Number("--inference-delay", 0)))
                        await Control(policy, policy, NativeTouchDevice.Simulated(), startup: startup);
                    break;
                case "probe":
                    using (var source = await new MuMuStartup(Required("--folder"), RequiredIndex()).OpenCapture())
                        await Probe(source, assets);
                    break;
                case "screenshot":
                    Emit("screenshot", await WorkerScreenshot.Capture(Required("--folder"), RequiredIndex()));
                    break;
                case "hayabusa":
                    await RunHayabusa(Required("--folder"), RequiredIndex(), assets, args.Contains("--observe-only"),
                        args.Contains("--hide-game-window"), startup!, args.Contains("--debug-hit-log"), startTraining, survivalTraining,
                        learnedPolicy, args.Contains("--record-policy-frames"), requireHighest, policyNinjutsu, retryUnspentWeapon,
                        args.Contains("--record-weapon-hud"));
                    break;
                case "boss-profile":
                    await RunBossProfile(Required("--folder"), RequiredIndex(), assets, Required("--boss-profile"),
                        args.Contains("--observe-only"), startup!, args.Contains("--debug-hit-log"), startTraining, Option("--boss-strategy-version"));
                    break;
                case "run":
                    var defaults = CaptureRates.Default;
                    var captureRates = new CaptureRates(CaptureFps("--work-fps", defaults.Work),
                        CaptureFps("--regional-watch-fps", defaults.RegionalWatch), CaptureFps("--combat-fps", defaults.Combat));
                    int taskOption = Array.IndexOf(args, "--daily-tasks");
                    string[] tasks = taskOption < 0 ? [] :
                        args.Skip(taskOption + 1).TakeWhile(arg => !arg.StartsWith("--", StringComparison.Ordinal))
                        .Distinct(StringComparer.Ordinal).ToArray();
                    if (tasks.Any(task => task is not ("monthly" or "limited" or "blessing" or "weapon" or "curse" or "house" or "friend_rice" or "pet_feed" or "rank" or "village" or "bounty_shop" or "daily_shop" or "arena_reward" or "arena_gale" or "budo" or "landlady_quiz" or "bounty" or "bounty_s" or "bounty_order" or "battle_pass" or "workshop" or "regional_boss" or "mail" or "family_boss" or "warm_snow" or "warm_snow_multi")))
                        throw new ArgumentException("每日任务名称无效。");
                    bool snowExplore = args.Contains("--warm-snow-explore");
                    if (snowExplore && !tasks.Contains("warm_snow", StringComparer.Ordinal))
                        throw new ArgumentException("雪落连续探索须启用雪落忍界任务。");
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
                    if (!int.TryParse(Option("--weekend-squad") ?? "0", out int weekendSquad) || weekendSquad is < 0 or > 20 ||
                        !weekend && args.Contains("--weekend-squad"))
                        throw new ArgumentException("周末小队需要启用周末活动，编号为 0 到 20，0 表示沿用当前小队。");
                    bool hidden = args.Contains("--hide-game-window");
                    if (!int.TryParse(Option("--join-interval-ms") ?? "30", out int joinInterval) ||
                        joinInterval is < 20 or > 1000)
                        throw new ArgumentException("加入队伍的间隔必须在 20 到 1000 毫秒之间。");
                    if (tasks.Length != 0 || intelligence || abyss || familyAbyss is not null || familyWar ||
                        familyWarFill || familyBossHelp || weekend || xumi || reverseBounty)
                        await RunDaily(Required("--folder"), RequiredIndex(), assets, tasks, Option("--pet-feed-reward") ?? "exp",
                            Option("--bounty-grade") ?? "A", !args.Contains("--no-bounty-active-invite"),
                            !args.Contains("--no-bounty-passive-invite"), intelligence ? Option("--activity-mode") ?? "daily" : null,
                            abyss, familyAbyss, familyWar, familyWarFill, familyBossHelp, xumi,
                            weekend && rotation is null ? Option("--weekend-mode") ?? "daily" : null,
                            Option("--weekend-activity") ?? "multiplayer", rotation, weekendSquad, hidden, startup!, bountySquad,
                            Option("--bounty-alt-name"), joinInterval, captureRates, reverseBounty, snowExplore, snowMultiplayerSquad,
                            autoReconnect);
                    else
                        throw new ArgumentException("未开启任何任务。");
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
                    using (var source = await new MuMuStartup(Required("--folder"), RequiredIndex()).OpenCapture())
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
                    {
                        using var matcher = new BountyBadgeMatcher(assets);
                        using var image = Cv2.ImRead(Required("--image"), ImreadModes.Grayscale);
                        var point = new ScreenPoint(Number("--x", 0), Number("--y", 0));
                        float score = matcher.Errors(image, [point])[0];
                        Emit("probe", new { backend = "OpenCV", error = score, rankS = matcher.IsS(image, point, 0) });
                        break;
                    }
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
                case "verify":
                case string verification when verification.StartsWith("verify-", StringComparison.Ordinal):
                    throw new ArgumentException($"请使用 Ninja3Worker.Tests.exe --mode {mode} 运行离线验证。");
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

    private static async Task<string> PrepareGame(string folder, int index, bool hidden, CancellationToken stop)
    {
        string package = await new MuMuStartup(folder, index).Prepare(hidden, message => Emit("status", message), stop);
        Emit("window-ready", hidden);
        return package;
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
        using var source = await new MuMuStartup(folder, index).OpenCapture(commands.Stopping);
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
        WorkerCommands commands, bool debugHitLog, bool startTraining = false, bool survivalTraining = false,
        bool learnedPolicy = false, bool recordPlayfield = false, bool requireHighest = false, bool policyNinjutsu = false,
        bool retryUnspentWeapon = false, bool recordWeaponHud = false)
    {
        using var vision = await HayabusaVisionSession.LoadAsync(assets, offlineCpu: false, commands.Stopping);
        Emit("backend", vision.Attacks.Backend);
        using var trial = Activities.HayabusaTrial.Factory(
            assets, vision.Player, vision.Attacks, observeOnly,
            message => Emit("status", message), value => Emit("hayabusa_timing", value), debugHitLog);
        if (survivalTraining)
        {
            if (trial is not IHayabusaSurvivalTraining survival)
                throw new InvalidOperationException("当前隼白策略未实现训练所生存模式。");
            survival.EnableSurvivalTraining();
            Emit("status", "已启用隼白训练所生存模式。");
        }
        using var ninjutsu = learnedPolicy && policyNinjutsu ? new BattleNinjutsuReader(assets) : null;
        using var runes = ninjutsu is null ? null : new HayabusaRelayNinjutsu(assets);
        if (learnedPolicy)
        {
            if (trial is not IHayabusaLearningTrial interactive)
                throw new InvalidOperationException("当前隼白策略未实现训练环境接口。");
            var control = new HayabusaLearningControl(Emit, recordPlayfield,
                ninjutsu is null ? null : rgba => HayabusaTrialView.PolicyNinjutsu(rgba, ninjutsu, runes!))
                { RetryUnspentWeapons = retryUnspentWeapon, RecordWeaponHud = recordWeaponHud };
            interactive.UseLearningControl(control);
            commands.TrainingAction = control.Receive;
        }
        string package = observeOnly
            ? await new MuMuStartup(folder, index).FindGamePackage(commands.Stopping)
            : await PrepareGame(folder, index, hidden, commands.Stopping);
        commands.ThrowIfStopped();
        using var source = new MuMuCapture(folder, index, package, commands.Stopping,
            observeOnly ? null : message => Emit("status", message));
        if (observeOnly)
        {
            await Control(trial, source, new ObserveOnlyTouch(), () => trial.Current, trial.Completion, periodicMetrics: true,
                startup: commands, reportActions: ReportActions);
            FlushHitLog();
            return;
        }
        await using var ocr = new OcrQueue(assets);
        using var training = startTraining ? Activities.TrainingProbe.Factory(assets, ocr, stage => Emit("training", stage),
            battlePolicy: new HayabusaTrainingBattle(trial)) : null;
        if (requireHighest)
        {
            if (training is not IHighestTrainingSettings settings)
                throw new InvalidOperationException("训练所策略不支持开局前核验关卡参数。");
            settings.RequireHighestSettings(png => Emit("hayabusa_training_settings", png));
        }
        using var preset = new PresetConfirmation(ocr, (IFramePolicy?)training ?? trial, systemAssets: assets,
            status: message => Emit("status", message));
        await Control(preset, source, new NativeTouchDevice(source), () => trial.Current,
            training is null ? trial.Completion : Task.WhenAny(trial.Completion, training.Completion).Unwrap(),
            periodicMetrics: true, ocr: ocr, startup: commands, reportActions: ReportActions);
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

    internal static bool AcceptsBountyInvitation(char grade, bool enabled, char regularGrade, string[] tasks) =>
        enabled && (grade == 'S' ? tasks.Contains("bounty_s", StringComparer.Ordinal) :
            grade == regularGrade && tasks.Contains("bounty", StringComparer.Ordinal));

    private static async Task RunDaily(string folder, int index, string assets, string[] tasks, string petReward,
        string bountyGrade, bool bountyActiveInvite, bool bountyPassiveInvite, string? activityMode,
        bool abyssEnabled, FamilyAbyssOptions? familyAbyss, bool familyWar, bool familyWarFill, bool familyBossHelp, bool xumiEnabled,
        string? weekendMode, string weekendActivity,
        IReadOnlyDictionary<string, string>? weekendRotation, int weekendSquad, bool hidden, WorkerCommands commands,
        int bountySquad, string? bountyAltName, int joinInterval, CaptureRates captureRates, bool reverseBounty, bool snowExplore,
        int? snowMultiplayerSquad, bool autoReconnect)
    {
        if (bountyGrade is not ("A" or "B" or "C" or "D"))
            throw new ArgumentException("每日普通悬赏等级必须为 A、B、C 或 D。");
        if (activityMode is not (null or "daily" or "continuous"))
            throw new ArgumentException("情报模拟战模式必须为 daily 或 continuous。");
        if (weekendMode is not (null or "daily" or "unlimited") &&
            !(weekendActivity == "brawl" && weekendMode == "silver") &&
            !(weekendActivity == "samescreen" && weekendMode == "review") &&
            (!int.TryParse(weekendMode, out int races) || races is < 4 or > 25))
            throw new ArgumentException("周末模式必须为 daily、unlimited、4 到 25，同屏竞速也支持 review，忍界乱斗也支持 silver。");
        if (weekendActivity is not ("multiplayer" or "samescreen" or "oni" or "brawl"))
            throw new ArgumentException("周末活动必须为 multiplayer、samescreen、oni 或 brawl。");
        if (weekendActivity == "oni" && weekendMode is not (null or "daily"))
            throw new ArgumentException("讨伐鬼族仅支持 daily 模式。");
        bool unlimitedBrawl = weekendRotation?.GetValueOrDefault("brawl") == "unlimited" ||
            weekendActivity == "brawl" && weekendMode == "unlimited";
        commands.ThrowIfStopped();
        using WeekendModel? weekend = weekendMode is not null && weekendActivity is "multiplayer" or "samescreen"
            ? await WeekendModel.Open(Path.Combine(assets, "weekend-matcher"), offlineCpu: false) : null;
        using WeekendModel? brawlHud = weekendMode is not null && weekendActivity == "brawl"
            ? await WeekendModel.OpenBrawlHud(assets) : null;
        commands.ThrowIfStopped();
        using IntelligencePortraits? intelligence = activityMode is not null
            ? await IntelligencePortraits.Open(assets, offlineCpu: false) : null;
        commands.ThrowIfStopped();
        using BountyBadgeMatcher? badges = tasks.Contains("bounty_s", StringComparer.Ordinal) ? new(assets) : null;
        commands.ThrowIfStopped();
        var progress = new DailyProgress(folder, index);
        var storedDeadline = tasks.Contains("house") || tasks.Contains("village")
            ? progress.ReadHouseDeadline(DateTimeOffset.UtcNow) : null;
        var houseRetry = tasks.Contains("house") || tasks.Contains("village") ? progress.ReadHouseProgress()?.RetryAt : null;
        long houseDeadlineTicks = houseRetry is null ? storedDeadline?.UtcTicks ?? 0 : 0;
        Emit("backend", weekend?.Backend ?? brawlHud?.Backend ?? intelligence?.Backend ?? "OpenCV / OnnxOCR (CPU)");
        await using var ocr = new OcrQueue(assets, idleUnloadAfterMs: 20_000);
        if (Environment.GetCommandLineArgs().Contains("--weekend-direct-control"))
        {
            // Explicit diagnostic handoff for an already open same-screen race.
            // Never route another activity or an ordinary multi-task run through it.
            if (weekend is null || weekendActivity != "samescreen" || weekendMode != "unlimited" ||
                tasks.Length != 0 || !Environment.GetCommandLineArgs().Contains("--weekend-wall-review"))
                throw new ArgumentException("直接接管仅用于同屏竞速单局复盘。");
            using var race = new WeekendRace(assets, ocr, weekend, weekendActivity, weekendMode,
                matchFinished: () => Emit("kill", 1));
            using var source = await new MuMuStartup(folder, index).OpenCapture(commands.Stopping);
            Emit("status", "同屏竞速单局复盘：直接接管当前比赛或大厅。");
            await Control(race, source, new NativeTouchDevice(source), completion: race.Completion,
                periodicMetrics: true, ocr: ocr, startup: commands, captureRates: captureRates);
            return;
        }
        bool waitsForA = bountyGrade == "A" && tasks.Contains("bounty", StringComparer.Ordinal);
        var rewardQuotas = new BountyRewardQuotas();
        var squadMemory = new BountySquadMemory();
        DateOnly? ordersUnavailable = null;
        bool receiveBounty = bountyPassiveInvite && (tasks.Contains("bounty", StringComparer.Ordinal) ||
            tasks.Contains("bounty_s", StringComparer.Ordinal));
        bool AcceptsInvite(BountyInvitation invite) =>
            AcceptsBountyInvitation(invite.Grade, bountyPassiveInvite, bountyGrade[0], tasks);
        await using var diagnostics = new RunDiagnostics(RunDiagnostics.PathFor(folder, index), assets,
            message => Emit("diagnostic", message));
        void Status(string message)
        {
            diagnostics.Status(message);
            Emit("status", message);
        }
        using var navigation = new TaskMenuNavigation(assets, ocr, AcceptsInvite, Status,
            squadMemory, bountySquadReady: () => bountySquad == 0 || squadMemory.Squad == bountySquad);
        using var daily = new DailySequence(Status, navigation: navigation,
            stayOnline: tasks.Length > 0 || abyssEnabled || familyAbyss is not null || familyWar || familyWarFill || familyBossHelp ||
                xumiEnabled || activityMode == "daily" ||
                weekendMode == "daily" || weekendRotation?.Values.Contains("daily", StringComparer.Ordinal) == true,
            resumeFamilyBossInvitation: familyBossHelp ? () =>
            {
                var guest = Activities.FamilyBoss.For("family-boss-invite")(assets, ocr, true, Status);
                return new(guest, guest, guest.Completion, () => { });
            } : null,
            invitationSquad: bountySquad, resumeInvitation: receiveBounty ? grade =>
            {
                var bounty = Activities.DailyBounty.For("bounty-invite")(assets, ocr, grade, badges, activeInvite: false,
                    passiveInvite: false, invitedMatch: true, status: Status,
                    rewardQuotas: rewardQuotas);
                return new(bounty, bounty, bounty.Completion, () => { });
            } : null);
        if (familyAbyss is not null)
        {
            foreach (bool rewards in new[] { false, true })
            {
                string label = rewards ? "家族深渊领奖" : "家族深渊挑战";
                var opens = FamilyAbyssSchedule.Opening(DateTimeOffset.UtcNow, rewards);
                daily.AddLongRunning(label, () =>
                {
                    var day = Today();
                    int completed = progress.ReadAbyssChallenges(day);
                    var activity = Activities.FamilyAbyssChallenge.For(rewards ? "family-abyss-rewards" : "family-abyss")(assets, ocr, familyAbyss, rewards,
                        Status, () => completed,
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
            var confirmed = new FamilyWarProgress();
            daily.AddLongRunning("家族战", () =>
            {
                confirmed.ResetForDay(Today());
                var activity = Activities.FamilyWarActivity.Factory(assets, ocr, familyWar, familyWarFill, Status, confirmed);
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
        bool limitedSignIn = tasks.Contains("limited", StringComparer.Ordinal);
        int calendarReceipts = 0;
        if (limitedSignIn)
        {
            daily.Add("限定十抽签到", () =>
            {
                DateOnly day = Today();
                if (progress.ReadLimitedSignIn(day))
                    return Checked("今日限定十抽签到已确认。");
                int observed = calendarReceipts;
                var signIn = Activities.LimitedSignIn.Factory(assets, () =>
                {
                    if (observed == calendarReceipts) return false;
                    observed = calendarReceipts;
                    return true;
                });
                return new(signIn, signIn, signIn.Completion, () =>
                {
                    progress.ConfirmLimitedSignIn(day);
                    Emit("status", "今日限定十抽签到已逐池检查。");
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
        if (tasks.Contains("budo", StringComparer.Ordinal) && BudoSchedule.ActiveOrNext(DateTimeOffset.UtcNow) is { } first)
        {
            BudoProgress? budo = null;
            daily.AddLongRunning("武道大会参与奖励", () =>
            {
                if (BudoSchedule.Current(DateTimeOffset.UtcNow) is not { } window) return null;
                if (budo?.Window != window) budo = new(window);
                var activity = Activities.BudoActivity.Factory(assets, ocr, budo, Status);
                return new(activity, activity, activity.Completion, () => Status(activity.CompletionStatus),
                    RecheckAt: () => BudoSchedule.ActiveOrNext(window.End)?.Start);
            }, eligible: () => BudoSchedule.Current(DateTimeOffset.UtcNow) is not null,
                recheckAt: first.Start, highPriority: true);
        }
        if (tasks.Contains("arena_gale", StringComparer.Ordinal))
        {
            daily.Add("竞技场疾风模式", () =>
            {
                DateOnly day = Today();
                if (progress.ReadArenaGale(day) is { Settled: true })
                    return Checked("今日竞技场疾风模式已结算。");
                var gale = Activities.ArenaGale.Factory(assets, ocr, progress, day, Status,
                    () => tasks.Contains("house") ? VillageSweep.FoodReserve(HouseDeadline(), DateTimeOffset.UtcNow) : 0);
                return new(gale, gale, gale.Completion, () => Emit("status", gale.Completion.Result
                    ? "今日竞技场疾风模式已结算。" : "可用饭团不足，15 分钟后复查竞技场疾风模式。"),
                    RecheckAt: () => gale.Completion.Result ? null : DateTimeOffset.UtcNow.AddMinutes(15));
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
            if (houseRetry is { } retry)
                Emit("status", retry <= DateTimeOffset.UtcNow ? "小屋等待原角色续练，将优先复查。" :
                    $"小屋等待原角色续练，预计 {retry.ToLocalTime():HH:mm} 复查。");
            else if (storedDeadline is { } cached)
                Emit("status", cached <= DateTimeOffset.UtcNow ? "小屋修炼已到期，将优先检查领取和续练。" :
                    $"小屋修炼预计于 {cached.ToLocalTime():g} 结束。");
            daily.Add("小屋修炼", () =>
            {
                var house = Activities.HouseTraining.Factory(assets, ocr, progress);
                return new(house, house, house.Completion, () =>
                {
                    var finishes = house.Completion.Result;
                    if (house.RetryReason is { } reason)
                    {
                        Interlocked.Exchange(ref houseDeadlineTicks, 0);
                        Emit("status", $"小屋修炼 · {reason}，预计 {finishes.ToLocalTime():HH:mm} 复查。");
                        return;
                    }
                    progress.ConfirmHouseDeadline(finishes);
                    Interlocked.Exchange(ref houseDeadlineTicks, finishes.UtcTicks);
                    Emit("status", $"小屋修炼预计于 {finishes.ToLocalTime():g} 结束。");
                }, RecheckAt: () => house.Completion.Result);
            }, recheckAt: houseRetry ?? storedDeadline, periodic: true);
        }
        if (tasks.Contains("bounty_order", StringComparer.Ordinal))
        {
            daily.AddLongRunning("清理 S 级召令悬赏", () =>
            {
                var owned = Activities.DailyBounty.For("bounty_order")(assets, ocr, 'S', null, bountyActiveInvite,
                    passiveInvite: false, status: Status, altName: bountyAltName, ownedOrdersOnly: true);
                return new(owned, owned, owned.Completion, () => Emit("status", owned.CompletionMessage));
            }, highPriority: true, squad: bountySquad);
        }
        foreach (var (id, grade) in new[] { ("bounty", bountyGrade[0]), ("bounty_s", 'S') })
        {
            if (!tasks.Contains(id, StringComparer.Ordinal))
                continue;
            daily.AddLongRunning($"{grade}级悬赏", () =>
            {
                var bounty = Activities.DailyBounty.For(id)(assets, ocr, grade, badges, bountyActiveInvite, bountyPassiveInvite,
                    quotaExhausted: grade == 'S' ? () => ordersUnavailable = Today() : null,
                    giveOrdersPriority: grade == 'A' && badges is not null
                        ? () => ordersUnavailable != Today() && !rewardQuotas.IsExhausted('S', Today()) : null,
                    regularHandlesSocial: grade == 'S' && tasks.Contains("bounty", StringComparer.Ordinal),
                    status: Status, rewardQuotas: rewardQuotas, altName: bountyAltName,
                    joinInterval: joinInterval);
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
            daily.AddPeriodic(progress, PeriodicCheck.Village, () =>
            {
                var village = Activities.VillageSweep.Factory(assets, ocr, HouseDeadline);
                return new(village, village, village.Completion, () => Emit("status", village.CompletionStatus),
                    RecheckAt: () => village.RecheckAt);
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
            daily.AddPeriodic(progress, PeriodicCheck.Patrol, () =>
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
            DateOnly? abyssRecheckDay = null;
            daily.AddLongRunning("深渊备战", () =>
            {
                DateOnly day = Today();
                var abyss = Activities.AbyssPreparation.Factory(assets, ocr);
                return new(abyss, abyss, abyss.Completion, () =>
                {
                    if (!abyss.NeedsRetry)
                    {
                        Emit("status", "三个深渊备战副本的奖励已确认领取。");
                        return;
                    }
                    if (abyssRecheckDay == day)
                        throw new ActivityDeferredTodayException("5 分钟复查后仍未能确认贡献，且仍有未达标奖励。");
                    abyssRecheckDay = day;
                    Emit("status", "三个深渊备战副本均已检查，部分副本贡献未能确认，5 分钟后复查一次。");
                }, RecheckAt: () => abyss.NeedsRetry ? DateTimeOffset.UtcNow.AddMinutes(5) : null);
            });
        }
        if (xumiEnabled)
        {
            daily.AddLongRunning("须弥幻境", () =>
            {
                var xumi = Activities.XumiTrials.Factory(assets, ocr);
                return new(xumi, xumi, xumi.Completion, () => Emit("status", "须弥幻境四项每日奖励已确认领取。"));
            }, eligible: () => XumiTrials.IsOpen(DateTimeOffset.UtcNow));
        }
        if (weekendRotation is not null)
        {
            var matches = new WeekendMatchProgress();
            daily.AddLongRunning("周末活动", () =>
            {
                var rotation = Activities.WeekendRotation.Factory(assets, ocr, weekendRotation, StartWeekend,
                    Status);
                return new(rotation, rotation, rotation.Completion, rotation.Save, () => rotation.RecheckAt);
            }, eligible: () => WeekendRotation.IsOpen(DateTimeOffset.UtcNow, weekendRotation.ContainsKey("oni")), squad: weekendSquad,
                afterOtherTasks: unlimitedBrawl, background: unlimitedBrawl, multiplayer: weekendRotation.ContainsKey("multiplayer"));

            async Task<DailySequence.Entry> StartWeekend(string active, string goal)
            {
                if (active == "oni") return StartOni();
                if (active == "brawl")
                {
                    var hud = await WeekendModel.OpenBrawlHud(assets);
                    try
                    {
                        var entry = StartBrawl(goal, matches, hud, ownsHud: true);
                        Emit("backend", hud.Backend);
                        return entry;
                    }
                    catch { hud.Dispose(); throw; }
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
            daily.AddLongRunning("讨伐鬼族", StartOni, eligible: () => WeekendOni.IsOpen(DateTimeOffset.UtcNow),
                squad: weekendSquad);
        }
        else if (weekendMode is not null && weekendActivity == "brawl")
        {
            var matches = new WeekendMatchProgress();
            daily.AddLongRunning("周末活动", () => StartBrawl(weekendMode, matches, brawlHud),
                eligible: () => WeekendBrawl.IsOpen(DateTimeOffset.UtcNow), squad: weekendSquad,
                afterOtherTasks: unlimitedBrawl, background: unlimitedBrawl);
        }
        else if (weekend is not null)
        {
            var matches = new WeekendMatchProgress();
            daily.AddLongRunning("周末竞速", () =>
            {
                var race = Activities.WeekendRace.For(weekendActivity)(assets, ocr, weekend, weekendActivity, weekendMode!, matches,
                    matchFinished: () => Emit("kill", 1));
                return new(race, race, race.Completion, () => Emit("status", "周末竞速目标已确认。"));
            }, eligible: () => WeekendRace.IsOpen(DateTimeOffset.UtcNow), checkDailyBeforeOpening: true, squad: weekendSquad,
                multiplayer: weekendActivity == "multiplayer");
        }

        DailySequence.Entry StartOni()
        {
            var oni = Activities.WeekendOni.Factory(assets, ocr, weekendSquad, Status,
                () => Emit("kill", 1), regionRecruit: true, squadMemory: squadMemory);
            return new(oni, oni, oni.Completion, () => Emit("status", "讨伐鬼族 1–3 星已完成。"));
        }

        DailySequence.Entry StartBrawl(string goal, WeekendMatchProgress matches, WeekendModel? hud, bool ownsHud = false)
        {
            var brawl = Activities.WeekendBrawl.Factory(assets, ocr, goal, matches, Status,
                () => Emit("kill", 1), hud, ownsHud);
            return new(brawl, brawl, brawl.Completion, () => Emit("status", "忍界乱斗目标已确认。"));
        }
        if (intelligence is not null)
        {
            daily.AddLongRunning("情报模拟战", () =>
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
            daily.AddLongRunning("创意工坊周任务", () =>
            {
                var workshop = Activities.CreativeWorkshop.Factory(assets, ocr, Status, progress);
                return new(workshop, workshop, workshop.Completion,
                    () => Emit("status", workshop.CompletionStatus),
                    RecheckAt: () => CreativeWorkshop.NextWeek(DateTimeOffset.UtcNow));
            }, eligible: () => CreativeWorkshop.IsOpen(DateTimeOffset.UtcNow));
        }
        if (tasks.Contains("warm_snow_multi", StringComparer.Ordinal))
        {
            daily.AddLongRunning("雪落忍界多人日常", () =>
            {
                var multi = Activities.WarmSnowMulti.Factory(assets, ocr, Status);
                return new(multi, multi, multi.Completion, () => Emit("status", multi.CompletionStatus));
            }, eligible: () => WarmSnowDailyPage.IsOpen(DateTimeOffset.UtcNow),
                checkDailyBeforeOpening: true, squad: snowMultiplayerSquad ?? bountySquad);
        }
        if (tasks.Contains("warm_snow", StringComparer.Ordinal))
        {
            daily.AddLongRunning(snowExplore ? "雪落忍界单人探索" : "雪落忍界单人日常", () =>
            {
                var snow = Activities.WarmSnow.Factory(assets, Status, snowExplore);
                return new(snow, snow, snow.Completion, () => Emit("status", snowExplore ? "雪落忍界本轮探索已安全收尾。" : "雪落忍界两项日常奖励均已确认领取。"));
            }, eligible: () => WarmSnowDailyPage.IsOpen(DateTimeOffset.UtcNow), checkDailyBeforeOpening: !snowExplore,
                afterOtherTasks: snowExplore, background: snowExplore);
        }
        if (tasks.Contains("regional_boss", StringComparer.Ordinal))
        {
            var startedDay = Today();
            bool alreadyAtCap = progress.ReadRegionalBossWins(startedDay) >= DailyProgress.RegionalBossDailyLimit;
            daily.AddLongRunning("地区首领", () =>
            {
                if (progress.ReadRegionalBossWins(Today()) >= 10)
                    return Checked("今日地区首领已成功结算 10 次。");
                var regional = Activities.RegionalBoss.Factory(assets, progress,
                    Status, joinInterval: joinInterval);
                return new(regional, regional, regional.Completion, () =>
                    Emit("status", "今日地区首领已成功结算 10 次。"));
            }, extras: true, eligible: () => !alreadyAtCap || Today() != startedDay,
                afterOtherTasks: true, squad: bountySquad, idleObserver: true);
        }
        if (tasks.Contains("family_boss", StringComparer.Ordinal))
        {
            daily.AddPeriodic(progress, PeriodicCheck.FamilyBoss, () =>
            {
                var boss = Activities.FamilyBoss.For("family-boss")(assets, ocr, false, Status);
                return new(boss, boss, boss.Completion, () => { },
                    RecheckAt: () => boss.WeeklyRecheckAt ?? DateTimeOffset.UtcNow + FamilyBoss.RetryInterval);
            });
        }
        if (reverseBounty)
        {
            daily.AddLongRunning("逆袭悬赏", () =>
            {
                commands.ThrowIfStopped();
                var model = new BountyBadgeMatcher(assets);
                HayabusaVisionSession? vision = null;
                try
                {
                    vision = HayabusaVisionSession.LoadAsync(assets, offlineCpu: false, commands.Stopping).GetAwaiter().GetResult();
                    var reverse = Activities.ReverseBounty.Factory(assets, model, vision, joinInterval, () => Emit("kill", 1), ocr);
                    Emit("backend", vision.Attacks.Backend);
                    return new(reverse, reverse, new TaskCompletionSource().Task, () => { });
                }
                catch
                {
                    vision?.Dispose();
                    model.Dispose();
                    throw;
                }
            }, extras: true, squad: bountySquad, background: true);
        }
        if (!daily.Empty)
        {
            string package = await PrepareGame(folder, index, hidden, commands.Stopping);
            commands.ThrowIfStopped();
            using var preset = new PresetConfirmation(ocr, daily, systemAssets: assets, status: Status, autoReconnect: autoReconnect,
                presetChanged: squadMemory.Forget, keepPreparedSquad: () => daily.KeepPreparedSquad,
                handleChannelPromotion: package == "com.pandadastudio.ninjamustdie3.m4399",
                restartGame: () => new MuMuStartup(folder, index).RelaunchGame(package, commands.Stopping),
                winterSignInConfirmed: limitedSignIn ? () =>
                {
                    calendarReceipts++;
                    Emit("status", "限定十抽签到 · 已确认当前活动的结神符奖励或签到勾。");
                } : null);
            using var source = new MuMuCapture(folder, index, package, commands.Stopping, Status);
            diagnostics.Context = () => daily.DiagnosticContext;
            await Control(preset, source, new NativeTouchDevice(source), completion: daily.Completion,
                periodicMetrics: true, ocr: ocr, startup: commands, captureRates: captureRates, diagnostics: diagnostics);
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
        using var source = await new MuMuStartup(folder, index).OpenCapture();
        await Control(policy, source, new NativeTouchDevice(source), completion: policy.Completion, ocr: ocr);
        if (policy.Completion.IsCompletedSuccessfully)
            Emit(network ? "network" : "preset", new { confirmed = await policy.Completion });
    }

    private static async Task Control(IFramePolicy policy, IFrameSource source, ITouchDevice device,
        Func<GameScreen?>? observe = null, Task? completion = null, bool periodicMetrics = false, OcrQueue? ocr = null,
        WorkerCommands? startup = null, Action? reportActions = null, CaptureRates? captureRates = null,
        RunDiagnostics? diagnostics = null)
    {
        using var localCommands = startup is null ? new WorkerCommands(Emit) : null;
        var commands = startup ?? localCommands!;
        if (commands.Stopping.IsCancellationRequested) return;
        using var touch = new TouchLoop(device, diagnostics);
        await touch.Initialized;
        await touch.Pause();
        if (commands.Stopping.IsCancellationRequested) return;
        var frames = new FrameLoop(source, policy, touch, captureRates, diagnostics);
        using var snapshots = new CancellationTokenSource();
        Task? snapshot = null;
        bool paused = true;
        long nextReport = Qpc.Now + Qpc.Milliseconds(1000);
        try
        {
            if (captureRates is not null || policy is SimulatedFrames) commands.BudgetChanged = frames.SetBudget;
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
            Emit("metrics", frames.Metrics(ocr?.Metrics(), live: true));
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
