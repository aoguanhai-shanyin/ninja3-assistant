namespace Ninja3Worker;

internal enum BoardIntent { Above, Below, Jump, Land, Roll }
internal enum BoardPattern { Cycle, Gap, GapJump, DepthGap, TrackingGap, Tracking, Orbit, MiddleSwords, TwoJumps, FirstGapThenFlip, LateTriple }

internal sealed record HayabusaRecipe(string Phase, BoardPattern Pattern, BoardIntent[] Steps, string[] Kinds, bool Repeat = true)
{
    public static readonly IReadOnlyDictionary<string, HayabusaRecipe> Catalog = new Dictionary<string, HayabusaRecipe>
    {
        ["p1_fire_1"] = new("P1", BoardPattern.LateTriple, [BoardIntent.Jump, BoardIntent.Jump, BoardIntent.Jump], ["fire"]),
        ["p1_fire_2"] = new("P1", BoardPattern.Gap, [], ["fire"]),
        ["p1_fire_3"] = new("P1", BoardPattern.Cycle, [BoardIntent.Land, BoardIntent.Jump, BoardIntent.Land], ["fire"]),
        ["p1_fire_4"] = new("P1", BoardPattern.FirstGapThenFlip, [BoardIntent.Below, BoardIntent.Above], ["fire"]),
        ["p1_sword_1"] = new("P1", BoardPattern.GapJump, [], ["slash"]),
        ["p1_sword_2"] = new("P1", BoardPattern.Tracking, [BoardIntent.Jump, BoardIntent.Below, BoardIntent.Above], ["slash"]),
        ["p1_sword_3"] = new("P1", BoardPattern.Cycle, [BoardIntent.Jump, BoardIntent.Below, BoardIntent.Above], ["slash"]),
        ["p1_shuriken_1"] = new("P1", BoardPattern.Gap, [], ["shuriken"]),
        ["p1_shuriken_2"] = new("P1", BoardPattern.Cycle, [BoardIntent.Below, BoardIntent.Above], ["shuriken"]),
        ["p1_shuriken_3"] = new("P1", BoardPattern.Cycle, [BoardIntent.Jump, BoardIntent.Below, BoardIntent.Roll, BoardIntent.Above], ["shuriken"]),
        ["p1_shuriken_4"] = new("P1", BoardPattern.Cycle, [BoardIntent.Below, BoardIntent.Roll, BoardIntent.Above, BoardIntent.Land], ["shuriken"]),
        ["p1_shuriken_34_variant"] = new("P1", BoardPattern.Gap, [], ["shuriken"]),
        ["p1_flash"] = new("P1", BoardPattern.Tracking, [BoardIntent.Below, BoardIntent.Above], ["flash"]),
        ["p1_flash_shuriken"] = new("P1", BoardPattern.Cycle, [BoardIntent.Below, BoardIntent.Above, BoardIntent.Jump], ["flash", "shuriken"]),
        ["p2_transition"] = new("P2", BoardPattern.MiddleSwords, [BoardIntent.Below, BoardIntent.Above, BoardIntent.Below, BoardIntent.Above], ["slash"], Repeat: false),
        ["p2_blackfire_1"] = new("P2", BoardPattern.Cycle, [BoardIntent.Below, BoardIntent.Above], ["blackfire"]),
        ["p2_blackfire_2"] = new("P2", BoardPattern.Gap, [], ["blackfire"]),
        ["p2_blackfire_tracking_short"] = new("P2", BoardPattern.Tracking, [BoardIntent.Jump, BoardIntent.Below, BoardIntent.Above], ["blackfire"]),
        ["p2_blackfire_tracking_long"] = new("P2", BoardPattern.TrackingGap, [], ["blackfire", "slash"]),
        ["p2_tracking_shuriken"] = new("P2", BoardPattern.Cycle, [BoardIntent.Below, BoardIntent.Above, BoardIntent.Jump], ["shuriken"]),
        ["p2_illusion_shuriken_1"] = new("P2", BoardPattern.DepthGap, [], ["shuriken"]),
        ["p2_illusion_shuriken_2"] = new("P2", BoardPattern.DepthGap, [], ["shuriken"]),
        ["p2_fork_sword"] = new("P2", BoardPattern.Cycle, [BoardIntent.Below, BoardIntent.Above], ["slash"]),
        ["p2_snake_sword"] = new("P2", BoardPattern.GapJump, [], ["slash"]),
        ["p2_tracking_sword"] = new("P2", BoardPattern.TrackingGap, [], ["slash"]),
        ["p3_transition"] = new("P3", BoardPattern.Tracking, [BoardIntent.Jump, BoardIntent.Below, BoardIntent.Roll, BoardIntent.Above], ["flash"]),
        ["p3_ground_slam_1"] = new("P3", BoardPattern.Cycle, [BoardIntent.Jump, BoardIntent.Land, BoardIntent.Below, BoardIntent.Above], ["slash", "flash"]),
        ["p3_ground_slam_2"] = new("P3", BoardPattern.Cycle, [BoardIntent.Jump, BoardIntent.Land, BoardIntent.Below, BoardIntent.Above], ["slash", "flash"]),
        ["p3_orbit_shuriken"] = new("P3", BoardPattern.Orbit, [BoardIntent.Below, BoardIntent.Above], ["shuriken", "flash"]),
        ["p3_fire_sword_1"] = new("P3", BoardPattern.TrackingGap, [], ["blackfire", "slash"]),
        ["p3_fire_sword_2"] = new("P3", BoardPattern.TrackingGap, [], ["blackfire"]),
        ["p3_fire_sword_3"] = new("P3", BoardPattern.Gap, [], ["blackfire", "slash"]),
        ["p4_transition"] = new("P4", BoardPattern.TwoJumps, [BoardIntent.Jump, BoardIntent.Land, BoardIntent.Jump, BoardIntent.Land], ["slash", "flash"], Repeat: false),
        ["p4_tracking_compound"] = new("P4", BoardPattern.Tracking, [BoardIntent.Jump, BoardIntent.Below, BoardIntent.Roll, BoardIntent.Above], ["blackfire", "slash", "flash"]),
        ["p4_clone_flash"] = new("P4", BoardPattern.Cycle, [BoardIntent.Below, BoardIntent.Above], ["flash"]),
        ["p4_clone_fire"] = new("P4", BoardPattern.Tracking, [BoardIntent.Jump, BoardIntent.Below, BoardIntent.Roll, BoardIntent.Above], ["blackfire"]),
    };
}
