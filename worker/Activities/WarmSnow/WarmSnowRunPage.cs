using OpenCvSharp;

namespace Ninja3Worker;

internal enum WarmSnowRunStage
{
    Unknown, TempleWalk, TempleExit, StatueApproach, Statue, ChooseSchool, ConfirmSchool, SchoolSelected,
    Chest, BookLoot, RelicLoot, BookSelect, BookConfirm, Gear, Equip, EmptySlot, Portal, SkipLoot, SafeRoom, BossConfirm, ChapterGuide, ChapterConfirm, RestStatueApproach, ClearGuide, ClearConfirm,
    DifficultyOpen, DifficultyEarlier, DifficultySelect, DifficultyKeep, DifficultyUnknown, DifficultyBacktrack
}

internal readonly record struct WarmSnowRunPage(WarmSnowRunStage Stage, ScreenPoint? Point = null,
    ScreenPoint? Exit = null, bool BareBook = false, bool RelicPreview = false, bool Unlabelled = false)
{
    internal static WarmSnowRunPage Read(GameScreenReader reader, Mat rgba, int? relics, int? kills, bool preserveEmptyGear, bool explore = false, bool skipRoomRelic = false, bool skipBlankPortal = false, bool? difficultyVerified = null)
    {
        ScreenPoint? M(string name, Rect? area = null) => reader.Match("warm-snow/" + name, area);
        ScreenPoint? D(string name) => reader.MatchOptional("warm-snow/difficulty-" + name);
        // The selector is available only in the pre-run temple. A paused or
        // resumed battle cannot enter this sequence.
        bool freshTemple = difficultyVerified.HasValue && M("temple") is not null;
        // The panel darkens and overlaps the temple HUD; confirm its own anchors.
        if (difficultyVerified.HasValue && D("close") is { } selectorClose && D("banner") is not null)
        {
            var keep = D("keep");
            var select = D("select");
            if (keep is not null || select is not null)
            {
                if (D("fine") is not null)
                    return keep is not null
                        ? new(WarmSnowRunStage.DifficultyKeep, keep, selectorClose)
                        : new(WarmSnowRunStage.DifficultySelect, select, selectorClose);
                return D("left") is { } left
                    ? new(WarmSnowRunStage.DifficultyEarlier, left, selectorClose)
                    : new(WarmSnowRunStage.DifficultyUnknown, Exit: selectorClose);
            }
        }
        if (freshTemple && difficultyVerified == false && D("open") is { } open)
            return new(WarmSnowRunStage.DifficultyOpen, open, Exit: M("room-menu"));

        if (M("school-confirm-title") is not null && M("school-confirm") is { } schoolConfirm)
            return new(WarmSnowRunStage.ConfirmSchool, schoolConfirm);

        if (explore && M("school-unlimited-title") is not null &&
            M("school-guanri") is not null && M("school-close") is { } unlimitedClose)
        {
            var selected = rgba.At<Vec4b>(528, 923);
            if (selected.Item0 >= 210 && selected.Item1 >= 154 && selected.Item0 > selected.Item2 + 32)
                return new(WarmSnowRunStage.SchoolSelected, unlimitedClose);
            return new(WarmSnowRunStage.ChooseSchool, M("school-select"));
        }

        if (M("school-title") is not null && M("school-shadow") is not null && M("school-close") is { } schoolClose)
        {
            bool Selected(int y)
            {
                var color = rgba.At<Vec4b>(y, 923);
                return color.Item0 >= 210 && color.Item1 >= 154 && color.Item0 > color.Item2 + 32;
            }
            if (Selected(528) || Selected(330))
                return new(WarmSnowRunStage.SchoolSelected, schoolClose);
            // The existing lower choice must also be visible, so a selected
            // branch or other screen cannot turn into a new selection.
            var lower = M("school-select");
            var upper = explore && lower is not null
                ? reader.Match("warm-snow/school-select", new Rect(820, 325, 208, 69), threshold: .88)
                : null;
            return new(WarmSnowRunStage.ChooseSchool, explore ? upper : lower);
        }

        if (M("book-title") is not null)
        {
            // A refresh-enabled book layout puts the refresh button at the old confirm position.
            // Match the enabled Learn label separately in each slot; a glowing card is not selection.
            if ((M("book-confirm-enabled", new(669, 652, 211, 56)) ??
                 M("book-confirm-enabled", new(530, 652, 218, 56))) is { } confirm)
                return new(WarmSnowRunStage.BookConfirm, confirm);
            // Preserve the fast-ninjutsu book. When it is absent, prefer reliable mitigation
            // over the visual-position fallback, which often picks a full-health-only buff.
            if (explore && (M("book-rage") ?? M("book-defense")) is { } chosenExplore)
                return new(WarmSnowRunStage.BookSelect, chosenExplore);
            if (!explore && M("book-empty") is { } empty) return new(WarmSnowRunStage.BookSelect, empty, BareBook: true);
            var chosen = M("book-vigor") ?? M("book-under") ?? M("book-fly");
            // Do not choose the card that quadruples incoming damage.
            if (chosen is null)
            {
                var trap = M("book-frenzy");
                chosen = new(trap is { X: < 451 } ? 640 : 315, 300);
            }
            return new(WarmSnowRunStage.BookSelect, chosen);
        }

        if (M("gear-close") is { } close &&
            (M("gear-menu") ?? (explore ? reader.Match("warm-snow/gear-menu", threshold: .86) : null)) is { } menu)
        {
            if (explore && (M("gear-pick") ?? M("gear-replace")) is { } transfer)
            {
                var incoming = WarmSnowRelics.ReadRank(rgba, new(820, 143, 147, 42));
                var centers = WarmSnowRelics.SlotCenters;
                var slots = new WarmSnowRelicRank[centers.Length];
                int selected = -1;
                for (int i = 0; i < centers.Length; i++)
                {
                    int y = centers[i];
                    var rim = rgba.At<Vec4b>(y, 106);
                    if (rim.Item0 >= 115 && rim.Item0 >= rim.Item2 + 8) selected = i;
                    slots[i] = M("gear-empty", new Rect(110, y - 44, 95, 90)) is not null
                        ? WarmSnowRelicRank.Empty
                        : WarmSnowRelics.ReadRank(rgba, new(126, y + 37, 61, 33));
                }
                if (selected >= 0)
                {
                    slots[selected] = M("gear-current-empty") is not null
                        ? WarmSnowRelicRank.Empty
                        : WarmSnowRelics.ReadRank(rgba, new(400, 143, 147, 42));
                    if (WarmSnowRelics.Choose(incoming, slots) is { } index)
                        return index == selected
                            ? new(WarmSnowRunStage.Equip, transfer, menu, RelicPreview: true)
                            : new(WarmSnowRunStage.EmptySlot, new(156, centers[index]), menu, RelicPreview: true);
                }
                return new(WarmSnowRunStage.Gear, close, menu, RelicPreview: true);
            }
            if (!explore && M("gear-pick") is { } equip && !preserveEmptyGear)
            {
                // Avoid core relic perks that replace the normal full-rage cast.
                bool openSlot = M("gear-current-empty") is not null;
                if (openSlot && new[] { 522, 406, 285 }.Any(Selected))
                    return new(WarmSnowRunStage.Equip, equip, menu);
                foreach (int y in new[] { 522, 406, 285 })
                    if (!Selected(y) && M("gear-empty", new Rect(110, y - 44, 95, 90)) is not null)
                        return new(WarmSnowRunStage.EmptySlot, new(156, y), menu);

                bool Selected(int y)
                {
                    var rim = rgba.At<Vec4b>(y, 106);
                    return rim.Item0 >= 115 && rim.Item0 >= rim.Item2 + 8;
                }
            }
            return new(WarmSnowRunStage.Gear, close, menu);
        }

        // This modal follows the final guide. Do not confuse it with the
        // "abandon run" entry in the settings menu.
        if (M("clear-confirm-title") is not null && M("clear-confirm-prompt") is not null &&
            M("clear-confirm-button") is { } settle)
            return new(WarmSnowRunStage.ClearConfirm, settle, Exit: new(889, 226));

        if (explore && M("chapter-title") is not null && M("chapter-enter") is { } enterChapter)
            return new(WarmSnowRunStage.ChapterConfirm, enterChapter, Exit: new(889, 226));

        if (M("boss-confirm-title") is not null && M("boss-confirm-prompt") is not null &&
            M("boss-confirm-enter") is { } enter)
            return new(WarmSnowRunStage.BossConfirm, enter, Exit: new(889, 226));

        if (M("warning-title") is not null && M("warning-go") is { } leave)
            return new(WarmSnowRunStage.SkipLoot, leave);

        if (freshTemple || M("temple") is not null)
        {
            // If resumed past the difficulty statue, walk back rather than
            // going through the gate before reading the selected difficulty.
            if (difficultyVerified == false && (M("temple-gate") is not null ||
                    M("statue-seven") is not null || M("statue-unlimited") is not null ||
                    M("statue-figure") is not null || M("statue-unlimited-figure") is not null))
                return new(WarmSnowRunStage.DifficultyBacktrack, new(1190, 570), Exit: M("room-menu"));
            if (explore && M("statue-unlimited") is { } unlimited)
                return new(WarmSnowRunStage.Statue, unlimited);
            if (!explore && M("statue-seven") is { } statue) return new(WarmSnowRunStage.Statue, statue);
            if (M("temple-gate") is { } gate) return new(WarmSnowRunStage.TempleExit, new(gate.X, 535));
            if (explore && M("statue-unlimited-figure") is { } unlimitedFigure)
                return new(WarmSnowRunStage.StatueApproach, new(unlimitedFigure.X, 568));
            if (!explore && M("statue-figure") is { } pedestal)
                return new(WarmSnowRunStage.StatueApproach, new(pedestal.X, 568));
            return new(WarmSnowRunStage.TempleWalk, new(75, 570));
        }

        if (M("room-time") is null || M("room-menu") is not { } roomMenu)
            return default;
        if (M("clear-guide-dialog") is { } ending &&
            M("clear-guide-npc", new Rect(Math.Clamp(ending.X - 152, 0, 1130), 389, 150, 108)) is { } guideNpc &&
            Math.Abs(ending.X - guideNpc.X - 98) <= 35)
            return new(WarmSnowRunStage.ClearGuide, new(guideNpc.X, guideNpc.Y + 35), roomMenu);
        if (M("room-chest") is { } chest) return new(WarmSnowRunStage.Chest, chest, roomMenu);
        // The first safe room can instead have a blue-soul vessel. Touching its
        // body collects the free souls and reveals the portals, like opening a chest.
        if (M("room-soul-vessel") is { } vessel) return new(WarmSnowRunStage.Chest, vessel, roomMenu);
        // The vessel's moving cyan glints lower template similarity. Keep the
        // regular match and require both body colors on the fallback match.
        if (reader.Match("warm-snow/room-soul-vessel", threshold: .84) is { } litVessel &&
            ConfirmLitVessel(rgba, litVessel))
            return new(WarmSnowRunStage.Chest, litVessel, roomMenu);
        if (M("loot-book") is { } book) return new(WarmSnowRunStage.BookLoot, book, roomMenu);
        // Refinement adds a bowl beside a smaller hand. Only the hand previews
        // equipment; never click the bowl or the midpoint in this layout.
        if (!skipRoomRelic && (!preserveEmptyGear || explore) &&
            M("loot-refine-bowl") is { } bowl && bowl.X <= 1130 &&
            M("loot-refine-pickup", new Rect(bowl.X + 62, bowl.Y - 33, 84, 66)) is { } hand &&
            Math.Abs(hand.X - bowl.X - 100) <= 14 && Math.Abs(hand.Y - bowl.Y) <= 8)
            return new(WarmSnowRunStage.RelicLoot, hand, roomMenu);
        if (!skipRoomRelic && (!preserveEmptyGear || explore) && M("loot-relic") is { } drop)
            return new(WarmSnowRunStage.RelicLoot, new(drop.X, Math.Min(drop.Y + 64, 650)), roomMenu);

        if (explore && !skipRoomRelic && M("loot-relic-right") is { } rightHalf)
        {
            var partial = new ScreenPoint(rightHalf.X - 22, rightHalf.Y + 65);
            if (WarmSnowRelics.HasGroundGlow(rgba, partial))
                return new(WarmSnowRunStage.RelicLoot, partial, roomMenu);
        }

        var relic = M("portal-relic");
        var bookDoor = M("portal-book");
        var soul = M("portal-soul");
        var encounter = M("label-guardian") ?? M("label-thunder") ?? M("label-bat") ?? M("label-boss");
        // Relative portal labels move with the camera. The loot class doesn't
        // identify an enemy. Only a confirmed encounter is prioritized for kills.
        var portal = (relics < 3 ? relic : null) ?? (kills < 3 ? encounter : null) ?? bookDoor ?? relic ?? soul ?? (explore ? encounter : null);
        if (portal is null && explore)
        {
            var guide = M("chapter-guide");
            // When the robe shifts or the NPC is near the right edge, require
            // both the real chapter dialogue and the adjacent NPC silhouette.
            if (guide is null && M("chapter-guide-dialog") is { } dialog &&
                reader.Match("warm-snow/chapter-guide",
                    new Rect(Math.Clamp(dialog.X - 128, 0, 1152), 393, 128, 98), threshold: .73) is { } variant &&
                Math.Abs(variant.X - (dialog.X - 68)) <= 24)
                guide = variant;
            if (guide is { } guidePoint)
                return new(WarmSnowRunStage.ChapterGuide, guidePoint, roomMenu);
        }
        // A named recovery door is still a valid route when the other door is
        // clipped. Keep it behind known rewards, enemies and chapter transitions.
        if (portal is null && explore && M("portal-healing") is { } healing)
            return new(WarmSnowRunStage.Portal, healing, roomMenu);
        if (portal is null && explore && !skipBlankPortal && WarmSnowUnlabelledPortal.Read(rgba) is { } blank)
            return new(WarmSnowRunStage.Portal, blank, roomMenu, Unlabelled: true);
        // The inter-chapter rest statue is not a school statue. Walking up to
        // the confirmed statue exposes the next unlabelled portal on its right.
        if (portal is null && explore && M("rest-statue") is { } rest)
            return new(WarmSnowRunStage.RestStatueApproach, new(rest.X, rest.Y + 110), roomMenu);
        return portal is { } next
            ? new(WarmSnowRunStage.Portal, new(next.X, Math.Clamp(next.Y + (encounter == next ? -55 : 15), 285, 445)), roomMenu)
            : new(WarmSnowRunStage.SafeRoom, Exit: roomMenu);
    }
    internal static bool ConfirmLitVessel(Mat rgba, ScreenPoint point)
    {
        var area = new Rect(point.X - 29, point.Y - 42, 58, 85);
        if (area.X < 0 || area.Y < 0 || area.Right > rgba.Cols || area.Bottom > rgba.Rows) return false;
        return WeekendVision.Share(rgba, area, static p =>
            p.Item0 >= 150 && p.Item1 > 115 && p.Item0 >= p.Item1 &&
            p.Item0 - p.Item2 >= 35 && p.Item1 - p.Item2 >= 22, step: 2) >= .10 &&
            WeekendVision.Share(rgba, area, static p =>
            p.Item2 > 52 && p.Item1 >= p.Item0 + 24 && p.Item2 >= p.Item0 + 10, step: 2) >= .40;
    }
}
