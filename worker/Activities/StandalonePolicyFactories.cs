namespace Ninja3Worker;

internal interface IBossDodgePolicy : IFramePolicy, IDisposable
{
    GameScreen? Current { get; }
    Task Completion { get; }
    object Metrics();
    void ReportDebug(Action<BossDodgeDebugEvent> publish);
    void ReportHits(Action<HayabusaHitEvent> publish);
    void CompleteHitLog();
}

internal readonly record struct BossDodgeObservation(bool Battle, string? Side, BossDodgeMove? Move, bool CuePresent,
    BossOnsetDetection? Detection = null, RopePosition? Position = null, HayabusaDodgeControls? Controls = null,
    HayabusaFlashResponse? FlashResponse = null, int? RopeHeight = null, double? PlayerVerticalVelocity = null);

internal sealed record BossFlashRayResolution(HayabusaMove? Move, string Reason,
    double? RayY = null, double? RayHalfHeight = null, BossDodgeEndpoint[]? Endpoints = null);

internal interface IBossDodgeTimeline
{
    bool Active { get; }
    long Triggered { get; }
    long Delivered { get; }
    void Observe(FrameStamp frame, BossDodgeObservation observed, TouchLoop touch, long now);
    void Cancel(FrameStamp frame, TouchLoop touch, string reason);
    void ReportDebug(Action<BossDodgeDebugEvent> publish);
    object Metrics(object? hitLog = null);
}

internal delegate IBossDodgeTimeline BossTimelineFactory(BossDodgeProfile profile, bool observeOnly,
    Action<string> status, bool debug = false, HayabusaDamageLog? damageLog = null);

internal delegate BossDodgeStrategy BossDodgeFactory();
internal sealed record BossDodgeStrategy(BossDodgePolicyFactory CreatePolicy, BossTimelineFactory CreateTimeline,
    Func<BossDodgeObservation, (HayabusaMove? Move, string Reason)> ResolveFlash,
    Func<BossDodgeObservation, BossFlashGeometry, BossOnsetDetection?, int?, float, BossFlashRayResolution> ResolveFlashRay)
{
    internal static (BossDodgeStrategy Strategy, string Version) Resolve(string? expected = null, string? directory = null)
    {
        var factory = Activities.BossDodgePolicy.For("boss-profile", directory);
        string version = ActivityPlugins.VersionOf(factory);
        if (expected is not null && expected != version)
            throw new InvalidDataException("Boss 策略版本已改变，请重新校验后启动。");
        return (factory(), version);
    }
}

internal delegate IBossDodgePolicy BossDodgePolicyFactory(string assets, HayabusaVisionSession vision,
    BossOnsetModel model, BossDodgeProfile profile, bool observeOnly, Action<string> status, bool debugHitLog, BossTimelineFactory createTimeline);

internal interface IHayabusaTrial : IFramePolicy, IDisposable
{
    GameScreen? Current { get; }
    Task Completion { get; }
    void ReportHits(Action<HayabusaHitEvent> publish);
    void CompleteHitLog();
    void ReportActionCounts(Action<Dictionary<string, int>> publish);
}

internal delegate IHayabusaTrial HayabusaTrialFactory(string assets, HayabusaPlayer player,
    HayabusaObjectModel attacks, bool observeOnly, Action<string> status, Action<object>? timing, bool debugHitLog);

internal interface IHayabusaSurvivalTraining
{
    void EnableSurvivalTraining();
}

internal interface IHayabusaLearningTrial
{
    void UseLearningControl(HayabusaLearningControl control);
}

internal interface IReverseBounty : IFramePolicy, IActivityCheckpoint, IDisposable { }

internal delegate IReverseBounty ReverseBountyFactory(string assets, BountyBadgeMatcher rank, HayabusaVisionSession vision,
    int joinInterval, Action onSettlement, OcrQueue ocr);

internal interface ITrainingProbe : IFramePolicy, IDisposable
{
    Task Completion { get; }
}

internal interface IHighestTrainingSettings
{
    void RequireHighestSettings(Action<string> evidence);
}

internal delegate ITrainingProbe TrainingProbeFactory(string assets, OcrQueue ocr, Action<string> report,
    Action<object>? combatReport = null, bool stopAtSetup = false, IFramePolicy? battlePolicy = null);
