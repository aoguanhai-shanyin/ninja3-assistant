using OpenCvSharp;

namespace Ninja3Worker;

internal sealed class TrainingCombatRules(SkillStart ninjutsu, SkillStart weapon) : IBattleSceneRule
{
    public static IBattleSceneRule Create(SkillStart ninjutsu, SkillStart weapon) =>
        new TrainingCombatRules(ninjutsu, weapon);

    public BattleIntent Apply(BountyBattleScreen screen, Mat rgba, BattleIntent baseline) =>
        baseline with { NinjutsuStart = ninjutsu, WeaponStart = weapon };

    public void Dispose() { }
}
