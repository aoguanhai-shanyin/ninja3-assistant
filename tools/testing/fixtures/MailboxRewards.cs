namespace Ninja3Worker;

// An independent activity DLL used only by verify_activity_plugins.py.
internal sealed class MailboxRewards(string assets) : IActivityStatus
{
    private readonly TaskCompletionSource finished = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private FrameStamp? recognized;
    public static IActivityStatus Create(string assets) => new MailboxRewards(assets);
    public Task Completion => finished.Task;
    public string CompletionStatus => assets + ":mail-v2";
    public void Recognize(FrameStamp stamp, ReadOnlySpan<byte> pixels)
    {
        if (pixels[0] == 1) recognized = stamp;
    }
    public void Decide(FrameStamp stamp, TouchLoop touch)
    {
        if (recognized == stamp) finished.TrySetResult();
    }
    public void Dispose() { }
}
