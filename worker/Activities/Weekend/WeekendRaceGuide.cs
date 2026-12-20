using OpenCvSharp;
using static Ninja3Worker.WeekendVision;

namespace Ninja3Worker;

internal static class WeekendRaceGuide
{
    internal static ScreenPoint? Read(Mat rgba)
    {
        if (rgba.Width != 1280 || rgba.Height != 720 || rgba.Type() != MatType.CV_8UC4) return null;

        // Slanted white reply and the strokes of 看我的吧！ Keep clear of the animated hand.
        if (!White(new(985, 638, 33, 31)) || !White(new(996, 681, 27, 4)) ||
            Ink(new(1096, 685, 31, 5)) < .9 || Ink(new(1025, 653, 22, 3)) < .60 ||
            Ink(new(1055, 651, 20, 3)) < .70 || Ink(new(1082, 647, 9, 16)) < .50 ||
            Ink(new(1120, 642, 10, 9)) < .55 || Ink(new(1143, 645, 4, 12)) is < .28 or > .65)
            return null;

        // The dimmed 多人竞速 heading and chequered flag belong to the introduction behind the guide.
        if (!Title(new(351, 155, 75, 82)) || !Title(new(454, 167, 55, 89)) ||
            !Title(new(532, 152, 65, 103)) || !Title(new(619, 150, 73, 109)) ||
            Share(rgba, new(998, 207, 39, 25), static p => Maximum(p) < 24, step: 4) < .9 ||
            Share(rgba, new(1031, 266, 31, 21), static p => Minimum(p) > 70 && Maximum(p) < 104, step: 4) < .9)
            return null;

        // 据说忍者总部即将召开一场所有忍者之间的实战竞 / 速，期待您的好成绩哦！
        // Check the bubble tail, blank space after the second line and the distinctive 一 and punctuation.
        if (!White(new(384, 513, 25, 4)) || !White(new(733, 529, 278, 31)) ||
            !White(new(717, 498, 20, 8)) || Ink(new(716, 508, 22, 3)) < .75 ||
            !White(new(474, 530, 24, 12)) || Ink(new(477, 545, 8, 10)) is < .1 or > .35 ||
            Ink(new(716, 533, 8, 20)) is < .08 or > .25)
            return null;
        return Text(496, 0, 10) && Text(496, 11, 22) && Text(528, 0, 1) && Text(528, 2, 10)
            ? new(1081, 653) : null;

        bool Text(int y, int start, int end)
        {
            // Three full-width characters occupy 80 px.
            for (int i = start; i < end; i++)
                if (Ink(new(448 + (80 * i + 1) / 3, y, 25, 25), 2) is < .16 or > .55) return false;
            return true;
        }

        bool White(Rect area) => Share(rgba, area, static p => Minimum(p) > 215, step: 3) >= .96;
        double Ink(Rect area, int step = 1) => Share(rgba, area, static p => Maximum(p) < 75, step);
        bool Title(Rect area) => Share(rgba, area, static p => Minimum(p) > 87 && Maximum(p) < 122, step: 4) > .25 &&
            Share(rgba, area, static p => Maximum(p) < 26, step: 4) > .18;
    }
}
