namespace Ninja3Worker;

internal readonly record struct BossDodgeEndpoint(string Action, double Y, double Separation);

internal sealed record BossDodgeDebugEvent(string Kind, long Frequency, long Generation, long Frame,
    long CapturedQpc, long RecordedQpc)
{
    public string? MoveId { get; init; }
    public string? OnsetClass { get; init; }
    public long CueGeneration { get; init; }
    public long CueFrame { get; init; }
    public long AnchorQpc { get; init; }
    public string? Side { get; init; }
    public float? Confidence { get; init; }
    public PlayerBody? Body { get; init; }
    public int? Step { get; init; }
    public string? Action { get; init; }
    public string? RequestedAction { get; init; }
    public RopePosition? Position { get; init; }
    public bool? RightUp { get; init; }
    public double? StayClearance { get; init; }
    public double? MoveClearance { get; init; }
    public string? GeometrySource { get; init; }
    public string? PredictionMethod { get; init; }
    public int? PlanningHorizonMs { get; init; }
    public int? CueRopeY { get; init; }
    public int? CurrentRopeY { get; init; }
    public double? RayY { get; init; }
    public double? RayHalfHeight { get; init; }
    public BossDodgeEndpoint[]? Endpoints { get; init; }
    public long? TargetQpc { get; init; }
    public long? DueQpc { get; init; }
    public long? DeadlineQpc { get; init; }
    public long? ReleaseQpc { get; init; }
    public long? StartedQpc { get; init; }
    public bool? Accepted { get; init; }
    public bool? Delivered { get; init; }
    public string? Reason { get; init; }
}
