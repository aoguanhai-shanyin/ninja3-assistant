namespace Ninja3Worker;

// One instance per worker. A retry replaces the screen reader, not the game's
// confirmed results. Never carry taps, unconfirmed rewards or room state over.
internal sealed class FamilyWarProgress
{
    private DateOnly day;
    public int TeamRuns { get; private set; }
    public int BattleChests { get; private set; }
    public bool ParticipationClaimed { get; private set; }
    public bool EndClaimed { get; private set; }

    public void ResetForDay(DateOnly today)
    {
        if (day == today) return;
        day = today;
        TeamRuns = BattleChests = 0;
        ParticipationClaimed = EndClaimed = false;
    }

    public void ConfirmTeamResult() => TeamRuns++;

    public void ConfirmChest(string? kind)
    {
        switch (kind)
        {
            case "战场": BattleChests++; break;
            case "参与": ParticipationClaimed = true; break;
            case "结束": EndClaimed = true; break;
        }
    }
}
