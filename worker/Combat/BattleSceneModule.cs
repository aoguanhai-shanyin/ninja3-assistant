namespace Ninja3Worker;

internal delegate IBattleSceneRule BattleSceneRuleFactory(SkillStart ninjutsu, SkillStart weapon);

// Scoped to one fight. Do not retain the loaded delegate in a global cache;
// disposal releases both the private rule and the collectible activity context.
internal sealed class BattleSceneModule : IBattleSceneRule
{
    private IBattleSceneRule? rule;
    private ActivityLoadContext? context;

    private BattleSceneModule(IBattleSceneRule inner, ActivityLoadContext loaded)
    {
        rule = inner;
        context = loaded;
    }

    public static IBattleSceneRule Open(string id, string? file, BattleSceneRuleFactory fallback,
        SkillStart ninjutsu, SkillStart weapon)
    {
        if (file is null) return fallback(ninjutsu, weapon);
        using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        var (load, factory) = ActivityPluginFile<BattleSceneRuleFactory>.Load(id, stream, fallback);
        try
        {
            return new BattleSceneModule(factory(ninjutsu, weapon), load);
        }
        catch
        {
            load.Unload();
            throw;
        }
    }

    public BattleIntent Apply(BountyBattleScreen screen, OpenCvSharp.Mat rgba, BattleIntent baseline) =>
        rule?.Apply(screen, rgba, baseline) ?? baseline;

    public void Dispose()
    {
        var current = rule;
        rule = null;
        try { current?.Dispose(); }
        finally
        {
            context?.Unload();
            context = null;
        }
    }
}
