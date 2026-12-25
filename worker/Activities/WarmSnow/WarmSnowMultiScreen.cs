namespace Ninja3Worker;

// The frame reader and replaceable activity share this HUD contract.
internal enum WarmSnowMultiPanel { Unknown, Home, Hall, Landing, List, Room, Results, Reward, Tooltip, Combat, Spectator, BuffPick, Relay, Maintenance }

internal readonly record struct WarmSnowMultiScreen(WarmSnowMultiPanel Panel, ScreenPoint? Action = null,
    ScreenPoint? Back = null, ScreenPoint?[]? Join = null, bool Ready = false,
    bool JoinRejected = false, bool RefreshCooling = false, int ThreePlayerRooms = 0, int FourPlayerRooms = 0, bool FinalBoss = false, string? Buff = null, int ClaimedTiles = 0);
