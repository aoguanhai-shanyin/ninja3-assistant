using System.Globalization;
using System.Text;
using OpenCvSharp;

namespace Ninja3Worker;

internal static class TestProgram
{
    // xUnit loads the assembly without calling Main. Both runners use the Worker's OpenCV settings.
    [System.Runtime.CompilerServices.ModuleInitializer]
    internal static void ConfigureOpenCv() => Cv2.SetNumThreads(1);

    private static async Task<int> Main(string[] args)
    {
        Console.InputEncoding = Console.OutputEncoding = new UTF8Encoding(false);
        ProtocolOutput.Start();
        try
        {
            if (args is ["--help"])
            {
                Emit("help", new[]
                {
                    "verify", "verify-ocr", "verify-ocr-idle", "verify-regional-boss", "verify-regional-boss-policy",
                    "verify-regional-boss-progress", "verify-regional-boss-scheduling",
                    "verify-regional-boss-listening", "verify-regional-boss-performance", "verify-regional-watch",
                    "verify-preset", "verify-monthly", "verify-free", "verify-limited", "verify-house",
                    "verify-friend-rice", "verify-pet", "verify-rank", "verify-village", "verify-shop", "verify-arena",
                    "verify-quiz", "verify-bounty-battle", "verify-daily-bounty", "verify-owned-bounty", "verify-intelligence",
                    "verify-abyss", "verify-family-abyss-battle", "verify-family-abyss-schedule", "verify-xumi",
                    "verify-xumi-combat", "verify-weekend", "verify-hayabusa", "verify-activity-plugins",
                    "verify-activity-settlement", "verify-output", "verify-sdk-session", "verify-network",
                    "verify-invite", "verify-vision-performance", "verify-combat-performance"
                });
                return 0;
            }
            string assets = Option("--assets") ?? Path.Combine(AppContext.BaseDirectory, "assets");
            switch (Required("--mode"))
            {
                case "verify-activity-plugins":
                    Emit("verification", ActivityPluginReplay.Verify(Required("--first"), Required("--second"), Required("--incompatible"), Required("--mail")));
                    break;
                case "verify":
                    Emit("verification", await SimulationReplay.Verify());
                    break;
                case "verify-output":
                    Emit("verification", ProtocolOutputReplay.Verify());
                    break;
                case "verify-vision-performance":
                    Emit("verification", VisionPerformanceReplay.Verify(Required("--repository"), assets,
                        Number("--rounds", 5), Option("--suite") ?? "all"));
                    break;
                case "verify-combat-performance":
                    Emit("verification", await CombatPerformanceReplay.Verify(Required("--repository"), assets,
                        Number("--rounds", 5), Option("--suite") ?? "all", args.Contains("--offline-cpu")));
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
                        Option("--repository") ?? Environment.CurrentDirectory, assets, Option("--plugin")));
                    break;
                case "verify-preset":
                    Emit("verification", await SimulationReplay.VerifyPreset(Required("--before"), Required("--after"), assets));
                    break;
                case "verify-network":
                    Emit("verification", await SimulationReplay.VerifyNetwork(Required("--before"), Required("--after"), assets));
                    break;
                case "verify-invite":
                    Emit("verification", await SimulationReplay.VerifyInvite(Required("--home"), Required("--invite"), assets));
                    break;
                case "verify-monthly":
                    Emit("verification", await SimulationReplay.VerifyMonthly(Required("--before"), Required("--after"), assets));
                    break;
                case "verify-free":
                    if (!Enum.TryParse(Required("--task"), true, out FreeDailyKind kind) || !Enum.IsDefined(kind))
                        throw new ArgumentException("验证任务须为 blessing、weapon 或 curse。");
                    Emit("verification", await SimulationReplay.VerifyFree(Required("--before"), Required("--after"), assets, kind));
                    break;
                case "verify-limited":
                    Emit("verification", await SimulationReplay.VerifyLimited(Required("--claimable"), Required("--reward"), Required("--claimed"), assets));
                    break;
                case "verify-house":
                    Emit("verification", await SimulationReplay.VerifyHouse(Required("--before"), Required("--prompt"), Required("--after"), assets));
                    break;
                case "verify-friend-rice":
                    Emit("verification", await SimulationReplay.VerifyFriendRice(Required("--inbox"), Required("--friends"), assets));
                    break;
                case "verify-pet":
                    Emit("verification", Option("--home") is { } petHome
                        ? await SimulationReplay.VerifyPetHome(petHome, Required("--after"), assets)
                        : await SimulationReplay.VerifyPet(Required("--before"), Required("--selected"), Required("--after"), assets));
                    break;
                case "verify-rank":
                    Emit("verification", await SimulationReplay.VerifyRank(Required("--daily"), Required("--daily-done"),
                        Required("--weekly"), Required("--weekly-done"), assets));
                    break;
                case "verify-village":
                    Emit("verification", await SimulationReplay.VerifyVillage(Required("--before"), assets, Option("--hall"),
                        args.Contains("--sweep"), Option("--locked-end")));
                    break;
                case "verify-shop":
                    Emit("verification", await SimulationReplay.VerifyShop(Required("--before"), Required("--prompt"), assets,
                        Option("--scroll")));
                    break;
                case "verify-arena":
                    Emit("verification", Option("--reward") is { } arenaReward
                        ? await SimulationReplay.VerifyArena(Required("--lobby"), arenaReward, assets)
                        : await SimulationReplay.VerifyArenaCountdown(Required("--lobby"), Required("--menu"), Required("--home"), assets));
                    break;
                case "verify-quiz":
                    Emit("verification", await SimulationReplay.VerifyQuiz(Required("--before"), Required("--after"), assets,
                        Option("--numeric-question"), Option("--numeric-feedback"), Option("--short-question")));
                    break;
                case "verify-bounty-battle":
                    Emit("verification", await SimulationReplay.VerifyBountyBattle(Required("--ground"), Required("--rope"),
                        Required("--boss"), assets));
                    break;
                case "verify-daily-bounty":
                    Emit("verification", await SimulationReplay.VerifyDailyBounty(Required("--hub"), Required("--tasks"),
                        Required("--board"), Required("--rank-board-model"), assets, Option("--expected-taps"), args.Contains("--rapid")));
                    break;
                case "verify-owned-bounty":
                    Emit("verification", await SimulationReplay.VerifyOwnedBounty(Required("--board"), Required("--owned-list"), assets));
                    break;
                case "verify-intelligence":
                    Emit("verification", await SimulationReplay.VerifyIntelligence(Required("--before"), assets,
                        Number("--expected-shop", -1)));
                    break;
                case "verify-family-abyss-battle":
                    Emit("verification", await FamilyAbyssBattleReplay.Verify(Option("--repository") ?? Environment.CurrentDirectory, assets));
                    break;
                case "verify-family-abyss-schedule":
                    Emit("verification", await FamilyAbyssScheduleReplay.Verify(Option("--abyss-progress-child")));
                    break;
                case "verify-abyss":
                    Emit("verification", await SimulationReplay.VerifyAbyss(Required("--other"), Required("--preparation"),
                        Required("--rewards"), Required("--relay"), assets));
                    break;
                case "verify-xumi":
                    Emit("verification", await SimulationReplay.VerifyXumi(Required("--tasks"), Required("--lobby"),
                        Required("--setup"), assets));
                    break;
                case "verify-weekend":
                    Emit("verification", await SimulationReplay.VerifyWeekend(Required("--summary"), Required("--tasks"), assets,
                        Option("--weekend-model") ?? Path.Combine(assets, "weekend-matcher")));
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
                    throw new ArgumentException("未知回放模式，可使用 --help 查看入口。");
            }
            return 0;
        }
        catch (Exception error)
        {
            Emit("error", error.Message);
            Console.Error.WriteLine(error);
            return 1;
        }
        finally { ProtocolOutput.Complete(); }

        string? Option(string name)
        {
            int index = Array.IndexOf(args, name);
            return index < 0 ? null : index + 1 < args.Length ? args[index + 1]
                : throw new ArgumentException($"缺少 {name} 的值。");
        }

        string Required(string name) => Option(name) ?? throw new ArgumentException($"缺少 {name}。");
        int Number(string name, int fallback) =>
            Option(name) is { } value ? int.Parse(value, CultureInfo.InvariantCulture) : fallback;
        int RequiredIndex()
        {
            int index = int.Parse(Required("--index"), CultureInfo.InvariantCulture);
            return index >= 0 ? index : throw new ArgumentException("实例编号必须大于或等于零。");
        }
    }

    private static void Emit(string name, object value) => ProtocolOutput.Publish(name, value);
}
