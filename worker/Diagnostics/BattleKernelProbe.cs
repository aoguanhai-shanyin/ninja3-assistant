using OpenCvSharp;

namespace Ninja3Worker;

// Explicitly started after the operator has opened a private training match.
// Never navigates, enters another battle or resumes after a settlement.
internal sealed class BattleKernelProbe(string assets, Action<string> report, SkillStart timing, string? sceneMod = null) : IFramePolicy, IDisposable
{
    private readonly Mat rgba = new();
    private readonly BountyBattleReader reader = new(assets, readGroundCoins: true);
    private readonly BattleKernel kernel = new(assets, trainingWeapons: true);
    private IBattleSceneRule? pendingRule = BattleSceneModule.Open("training-combat", sceneMod,
        TrainingCombatRules.Create, timing, SkillStart.AsSoonAsReady);
    private readonly TaskCompletionSource completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private BountyBattleScreen screen;
    private long started, lastActive;
    private bool opened;
    private BountyTerrain previous;
    public CaptureContext CaptureMode => CaptureContext.Combat;
    public Task Completion => completion.Task;

    public void Recognize(FrameStamp frame, ReadOnlySpan<byte> pixels)
    {
        GameScreenReader.CopyUpright(pixels, rgba);
        screen = reader.Read(frame, rgba, chargeThroughoutBattle: true);
    }

    public void Decide(FrameStamp frame, TouchLoop touch)
    {
        if (completion.Task.IsCompleted) return;
        long now = frame.CapturedAt;
        if (started == 0) started = now;
        if (!opened && now - started > Qpc.Milliseconds(55_000) ||
            opened && now - lastActive > Qpc.Milliseconds(13_000) ||
            now - started > Qpc.Milliseconds(180_000))
        {
            kernel.ReplaceRule(null, frame, touch);
            completion.TrySetResult();
            return;
        }
        if (screen.Active)
        {
            if (!opened)
            {
                kernel.ReplaceRule(pendingRule, frame, touch);
                pendingRule = null;
                report($"忍术起手策略：{timing}，规则来源：{(sceneMod is null ? "内置" : "活动 DLL")}。");
            }
            opened = true;
            lastActive = now;
        }
        if (previous != screen.Terrain)
        {
            previous = screen.Terrain;
            report($"训练所地形：{screen.Terrain}，在绳索：{screen.OnRope}。");
        }
        if (opened) kernel.Decide(screen, rgba, touch, report);
    }

    public void Dispose()
    {
        kernel.Dispose();
        pendingRule?.Dispose();
        pendingRule = null;
        reader.Dispose();
        rgba.Dispose();
    }
}
