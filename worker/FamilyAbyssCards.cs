using System.Text.RegularExpressions;
using OpenCvSharp;

namespace Ninja3Worker;

internal sealed partial class FamilyAbyssChallenge
{
    private static readonly Rect CardButton = new(770, 523, 300, 98), Inventory = new(8, 655, 1257, 50);
    private const string SeasonCard = "顽爆全场|頑爆全場|嘭叽水弹|化雷一闪";
    private readonly Dictionary<string, bool> percentCards = new();
    private readonly HashSet<string> equippedThisVisit = [];
    private int checkedSlot, targetSlot;
    private bool selectingSlot, triedAutoEquip, scannedInventory, closingCards;
    private string? inspecting, inventorySignature, awaitingEquip;

    private void BeginCards()
    {
        checkedSlot = 0;
        targetSlot = -1;
        selectingSlot = triedAutoEquip = scannedInventory = closingCards = false;
        inspecting = inventorySignature = awaitingEquip = null;
        equippedThisVisit.Clear();
    }

    private bool CardPanel(FrameStamp frame, TouchLoop touch, Func<ScreenPoint?, int, bool> tap)
    {
        if (floor is not { } depth) return false;
        // A detail dialog sits on top of both rows. Only the central action belongs to it.
        if (Find("品质", new(490, 233, 200, 91)) is not null)
        {
            var takeOff = Find("^卸下$", CardButton);
            if (depth < options.CardFloor && takeOff is { } remove) tap(remove.Center, 380);
            else if (inspecting is not null && takeOff is not null)
            {
                if (Find(".+", new(515, 326, 540, 183)) is not { } effect) return true;
                percentCards[inspecting] = Regex.IsMatch(effect.Text,
                    "(?i)(?:BOSS|首领|目标|敌人).{0,28}(?:最大生命|生命上限|血量上限|总血量|生命值.{0,12}%)|(?:%|百分比).{0,8}(?:最大生命|生命上限|总血量)");
                if (tap(new(1130, 420), 320)) inspecting = null;
            }
            else if (targetSlot >= 0 && Find("^装备$", CardButton) is { } equip && tap(equip.Center, 400))
                selectingSlot = true;
            return true;
        }
        if (Find("深[渊淵]卡只能|每张卡只能使用一次", new(130, 393, 1015, 65)) is null) return false;
        if (closingCards)
        {
            tap(new(1220, 45), 600);
            return true;
        }
        if (selectingSlot)
        {
            if (targetSlot >= 0 && tap(new(Slots[targetSlot], 205), 450))
            {
                selectingSlot = false;
                targetSlot = -1;
            }
            return true;
        }
        var equipAll = Find("一键装配", new(1030, 336, 210, 70));
        var removeAll = Find("一键卸下", new(1030, 336, 210, 70));
        if (equipAll is null && removeAll is null) return true;
        var names = new string?[Slots.Length];
        for (int i = 0; i < Slots.Length; i++)
        {
            int x = Slots[i];
            if (Find("未选择", new(x - 95, 165, 190, 95)) is not null) continue;
            if (Find(".+", new(x - 95, 281, 190, 58)) is not { } name) return true;
            names[i] = name.Text;
        }
        if (awaitingEquip is not null)
        {
            equippedThisVisit.Add(awaitingEquip);
            awaitingEquip = null;
        }
        int empty = Array.IndexOf(names, null);
        if (depth < options.CardFloor)
        {
            if (names.Any(name => name is not null))
            {
                if (removeAll is { } clear) tap(clear.Center, 500);
                else tap(new(Slots[Array.FindIndex(names, name => name is not null)], 205), 380);
                return true;
            }
        }
        else
        {
            bool preparePercent = options.PercentMode == "floor" ? depth <= options.PercentValue : PercentEnabled();
            if (preparePercent && !scannedInventory && !names.Any(IsSeasonCard))
            {
                if (Find(SeasonCard, Inventory) is { } season && !equippedThisVisit.Contains(season.Text))
                {
                    Equip(season, empty < 0 ? Slots.Length - 1 : empty);
                    return true;
                }
                // Card stock is a horizontal strip. Equal labels after a full swipe mark its end.
                string signature = Find(".+", Inventory)?.Text ?? "";
                if (signature.Length > 0 && signature != inventorySignature)
                {
                    if (touch.Swipe(frame, new(1110, 575), new(250, 575), durationMs: 400))
                    {
                        inventorySignature = signature;
                        nextTap = Qpc.Now + Qpc.Milliseconds(880);
                    }
                    return true;
                }
                scannedInventory = true;
            }
            if (empty >= 0)
            {
                foreach (var hit in OcrLabels.Find(words,
                    "(?:真[·・.]?)?群体(?:冰晶|风刃|火球|伏魔咒|麻痹符|[火水风雷]精灵)|真[·・.]?一文字|冰锥术|火球术", Inventory))
                {
                    if (equippedThisVisit.Contains(hit.Text) || names.Contains(hit.Text) ||
                        !OcrLabels.SameGlyphs(evidence, bgra, hit.Bounds, dark: true)) continue;
                    Equip(hit, empty);
                    return true;
                }
                if (!triedAutoEquip && equipAll is { } fill)
                {
                    triedAutoEquip = tap(fill.Center, 500);
                    return true;
                }
            }
            for (; checkedSlot < Slots.Length; checkedSlot++)
            {
                if (names[checkedSlot] is not { } name) continue;
                bool percent = IsSeasonCard(name);
                if (!percent && !percentCards.TryGetValue(name, out percent) &&
                    !Regex.IsMatch(name, "战鼓|纸人|疾风步|雷盾|冥思|眩晕符|冰晶|火球|风刃|伏魔咒|一文字|精灵|麻痹符|通灵号角"))
                {
                    if (tap(new(Slots[checkedSlot], 205), 350)) inspecting = name;
                    return true;
                }
                battle.RememberCard(rgba, new Rect(Slots[checkedSlot] - 35, 170, 70, 70), percent);
            }
        }
        if (tap(new(1220, 45), 600))
        {
            closingCards = true;
            preparedFloor = depth;
            Report(depth < options.CardFloor ? $"第 {depth} 层低于装卡层数，已核对空卡槽。" :
                $"已核对第 {depth} 层卡牌：{string.Join("、", names.Where(n => n is not null))}。");
        }
        return true;

        void Equip(OcrLabels.Hit hit, int slot)
        {
            if (!tap(new(hit.Center.X, 564), 400)) return;
            targetSlot = slot;
            awaitingEquip = hit.Text;
        }
    }

    private static bool IsSeasonCard(string? name) => name is not null && Regex.IsMatch(name, SeasonCard);
}
