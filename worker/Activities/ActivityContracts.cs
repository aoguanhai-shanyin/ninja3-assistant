namespace Ninja3Worker;

// Values crossing from a replaceable activity into scheduling and progress storage belong to the host.
internal interface IActivity : IFramePolicy, IDisposable { Task Completion { get; } }
internal interface IActivity<T> : IFramePolicy, IDisposable { Task<T> Completion { get; } }
internal interface IActivityStatus : IActivity { string CompletionStatus { get; } }
internal interface IFamilyAbyssActivity : IActivity;
internal interface IFamilyBossActivity : IActivity { DateTimeOffset? WeeklyRecheckAt { get; } }
internal interface IAbyssPreparation : IActivity { bool NeedsRetry { get; } }
internal interface IVillageActivity : IActivityStatus { DateTimeOffset? RecheckAt { get; } }
internal interface IHouseActivity : IActivity<DateTimeOffset> { string? RetryReason { get; } }
internal interface IPetActivity : IActivityStatus
{
    DateTimeOffset? RecheckAt { get; }
    int UsedMaterials { get; }
}
internal interface IWeekendRotation : IActivity, IActivityCheckpoint
{
    bool MayQueueMultiplayer => true;
    DateTimeOffset? RecheckAt { get; }
    void Save();
}
internal interface IBountyActivity : IActivity, IActivityCheckpoint
{
    string CompletionMessage { get; }
    bool HasExpandedInvitation { get; }
    bool CanRecheckInterruptedScene => false;
    bool WaitingForInvitation { get; }
    bool MayRecruitWhenIdle { get; }
    bool RewardQuotaExhausted { get; }
    bool FinishedInvitedRound { get; }
    void RecheckTeamRewards();
}

internal enum FreeDailyKind { Blessing, Weapon, Curse }

internal enum SignInAction { Wait, Claim, ScrollForward, ScrollBack, Complete }

internal readonly record struct SignInDecision(SignInAction Action, int? Count = null, ScreenPoint? Reward = null);
