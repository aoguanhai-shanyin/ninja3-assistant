namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    private static ReplayStep[] XumiSettlementSteps()
    {
        const string run = "tests/fixtures/runtime/xumi/runs/20261119-125304-988100/";
        return [
            new(run + "0041-result_next-continue.png", 976, 635),
            new(run + "0051-result_done-settle.png", 890, 635),
            new(run + "0053-daqian_setup-tap.png", 47, 40),
            new(run + "0055-lobby-tap.png", 1104, 52),
            new(run + "0056-tasks-tap.png", 960, 225, 25),
            new(run + "0057-unknown-tap.png", 638, 646),
            new(run + "0058-tasks-tap.png", 1078, 118),
            new(run + "0059-lobby-tap.png")
        ];
    }
}
