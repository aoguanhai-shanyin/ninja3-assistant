namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static ReplayStep[] ReadyTeammateSteps(string room)
    {
        const string formal = "tests/fixtures/evidence/2026-11-24/daily-152/formal/";
        const string roster = formal + "101330.984.png";
        const string lastPage = formal + "101335.044.png";
        const string stranger = "tests/fixtures/evidence/2026-11-23/instance-login/mutual-invite/guest-family.png";
        // Only the family objective remains. The selected family member is the second row.
        ReplayStep[] recruit = [.. BountySocialSteps(familyOnly: true)[..7],
            new(FullFriendRoster, 1040, 60), .. ConfirmRosterTop(roster), new(roster, 1211, 232)];
        return room switch
        {
            "invited" => [.. recruit, new(lastPage, 750, 350), new(formal + "101339.134.png", 1110, 663, 24),
                new(formal + "095404.974.png")],
            // The game can close the roster after the invite. Continue recruiting when the
            // occupied card is a different player or the invited player has not joined.
            "stranger" => [.. recruit, new(stranger, 892, 338, 28), new(roster, 750, 350), new(stranger)],
            "empty" => [.. recruit, new(formal + "095502.192.png", 640, 338, 28), new(roster, 750, 350),
                new(formal + "095502.192.png")],
            _ => throw new ArgumentOutOfRangeException(nameof(room))
        };
    }
}
