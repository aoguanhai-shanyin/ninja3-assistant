namespace Ninja3Worker;

internal readonly partial record struct GameScreen
{
    private ScreenPoint? FindNavigation(GameControl control) => control switch
    {
        GameControl.OpenGatheringHall => Is(GameScene.Home) ? new(865, 600) : null,
        GameControl.OpenSquad => Is(GameScene.Home) ? new(154, 646) : null,
        GameControl.OpenFamilyHall => Is(GameScene.Home) ? new(1010, 450) : null,
        GameControl.OpenMail => Is(GameScene.Home) ? new(1145, 42) : null,
        GameControl.OpenDuelArena => Is(GameScene.Home) && Entry.HasValue ? new(1110, 625) : null,
        GameControl.OpenHouse => Is(GameScene.Home) && Entry.HasValue ? new(143, 195) : null,
        GameControl.OpenNinjaRank => Is(GameScene.Home) && Entry.HasValue ? new(65, 50) : null,
        GameControl.OpenFriends => Is(GameScene.Home) ? OpenFriends : null,
        GameControl.OpenRiceInbox => Is(GameScene.Friends) ? Entry : null,
        GameControl.OpenShop => Is(GameScene.Home) && Entry is { } summon ? new(summon.X - 104, summon.Y) : null,
        GameControl.OpenDailyShop => Scene is GameScene.Shop or GameScene.LimitedShop or GameScene.BountyShop
            ? new(1000, 690) : null,
        GameControl.OpenBountyShop => Scene switch
        {
            GameScene.Shop => new(755, 690),
            GameScene.LimitedShop or GameScene.DailyShop => new(1190, 378),
            _ => null
        },
        _ => throw new ArgumentOutOfRangeException(nameof(control))
    };
}
