namespace Ninja3Worker;

internal sealed class WeekendMatchProgress
{
    private DateOnly day;
    public int Completed { get; private set; }
    public void ResetForDay(DateOnly today)
    {
        if (today != day)
        {
            Completed = 0;
            day = today;
        }
    }
    public void Record() => Completed++;
}
