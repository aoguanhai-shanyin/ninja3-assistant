using OpenCvSharp;

namespace Ninja3Worker;

internal static partial class ActivitySettlementReplay
{
    // The archive ends in dungeon two. Reuse the actual reward stamp and tab
    // colors to exercise the three-dungeon completion gate separately.
    private static ReplayStep[] AbyssClaimFixtures(string directory, string home)
    {
        List<ReplayStep> route = [];
        string list = directory + "select.png";
        for (int i = 0; i < AbyssScreen.DungeonTabs.Length; i++)
        {
            int dungeon = i;
            Action<Mat> selected = image => SelectTab(image, dungeon);
            route.Add(new(list, 494, 441, Compose: selected));
            string panel = directory + "sequential-checkpoint.png";
            route.Add(new(panel, 920, 436, Compose: image =>
            {
                selected(image);
                // The first reward is already claimed; the second is now available.
                using var gold = new Mat(image, new Rect(745, 300, 100, 12));
                using var button = new Mat(image, new Rect(871, 423, 103, 26));
                button.SetTo(Cv2.Mean(gold));
            }));
            route.Add(new(panel, 984, 201, Compose: image =>
            {
                selected(image);
                using var claimed = new Mat(image, new Rect(650, 272, 335, 67));
                using var second = new Mat(image, new Rect(650, 403, 335, 67));
                claimed.CopyTo(second);
            }));
            ScreenPoint next = i == 2 ? new(42, 43) : AbyssScreen.DungeonTabs[i + 1];
            route.Add(new(list, next.X, next.Y, Compose: selected));
        }
        route.Add(new(directory + "dungeons.png", 52, 56));
        route.Add(new(directory + "family.png", 90, 65));
        route.Add(new(home));
        return route.ToArray();

        static void SelectTab(Mat image, int dungeon)
        {
            if (dungeon == 0)
                return;
            Rect Marker(int i) => new(AbyssScreen.DungeonTabs[i].X - 110, 700, 35, 16);
            using var first = new Mat(image, Marker(0));
            using var target = new Mat(image, Marker(dungeon));
            using var original = first.Clone();
            target.CopyTo(first);
            original.CopyTo(target);
        }
    }
}
