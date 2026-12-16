using OpenCvSharp;

namespace Ninja3Worker;

internal readonly record struct WarmSnowBattleControls(bool OnRope, ScreenPoint Left, ScreenPoint Right,
    ScreenPoint SchoolButton, bool BelowRope = false, bool SchoolReady = false, bool SchoolCooling = false,
    ScreenPoint? FlightReady = null, bool FlightDark = false, bool Guanri = false, bool FreeFlight = false,
    bool ReversedRopeButtons = false)
{
    internal ScreenPoint DownButton => ReversedRopeButtons ? Right : Left;
    internal ScreenPoint UpButton => ReversedRopeButtons ? Left : Right;

    // The caller has already identified the multiplayer HUD, where the school icon may be covered.
    public static WarmSnowBattleControls? ReadMultiplayer(GameScreenReader reader, Mat rgba) =>
        Read(reader, rgba, requireSchool: false);

    public static WarmSnowBattleControls? Read(GameScreenReader reader, Mat rgba) =>
        Read(reader, rgba, requireSchool: true);

    private static WarmSnowBattleControls? Read(GameScreenReader reader, Mat rgba, bool requireSchool)
    {
        // Require the event-specific school icon plus a matched pair of
        // movement icons. Either half can disappear during transitions.
        var readyIcon = reader.Match("warm-snow/skill-shadow") ?? reader.Match("warm-snow/skill-swords");
        var schoolIcon = readyIcon;
        // The cooldown digits cover the center, not the upper edge of the school button.
        if (schoolIcon is null && reader.Match("warm-snow/skill-swords-cooldown-top") is { } rim)
            schoolIcon = new(rim.X, rim.Y + 26);
        bool schoolReady = readyIcon.HasValue, schoolCooling = !schoolReady && schoolIcon.HasValue;
        var flight = reader.MatchOptional("warm-snow/skill-flight-ready");
        bool flightDark = flight is null && reader.MatchOptional("warm-snow/skill-flight-dark") is not null;
        // The Guanri outer crest survives the count and greyscale overlays.
        // Infinity is an independent positive signal of the free-fire state.
        bool guanri = reader.MatchOptional("warm-snow/guanri-flight") is not null;
        bool freeFlight = guanri && reader.MatchOptional("warm-snow/guanri-infinity") is not null;
        if (guanri)
        {
            schoolIcon = new(970, 535);
            schoolReady = reader.MatchOptional("warm-snow/wuxiang-ready") is not null;
            schoolCooling = !schoolReady && freeFlight;
            flight = freeFlight || WeekendVision.Share(rgba, new(286, 500, 46, 21), static p =>
                    p.Item0 >= 125 && p.Item0 - p.Item2 >= 45, step: 2) >= .075 ? new(308, 535) : null;
            flightDark = flight is null;
        }
        if (requireSchool && schoolIcon is null && flight is null && !flightDark) return null;
        var school = schoolIcon.GetValueOrDefault();
        if (reader.Match("warm-snow/motion-down") is { } down)
        {
            // Above the rope the right button is jump; under it the right
            // button is up. The down control establishes the rope context.
            var up = reader.Match("warm-snow/motion-up");
            var right = up ?? reader.Match("warm-snow/motion-jump");
            return right is { } button ? new(true, down, button, school, up.HasValue, schoolReady, schoolCooling, flight, flightDark, guanri, freeFlight) : null;
        }
        if (reader.Match("warm-snow/motion-slide") is { } slide &&
            reader.Match("warm-snow/motion-jump") is { } jump) return new(false, slide, jump, school, SchoolReady: schoolReady, SchoolCooling: schoolCooling, FlightReady: flight, FlightDark: flightDark, Guanri: guanri, FreeFlight: freeFlight);
        // In the shadow phase the runner is above the rope with up on the left and down
        // on the right. An isolated up arrow cannot distinguish this from a normal lower lane.
        if (reader.Match("warm-snow/left-up") is { } leftUp &&
            reader.Match("warm-snow/right-down") is { } rightDown)
            return new(true, leftUp, rightDown, school, false, schoolReady, schoolCooling, flight, flightDark,
                guanri, freeFlight, ReversedRopeButtons: true);
        return null;
    }
}
