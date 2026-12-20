using OpenCvSharp;
using static Ninja3Worker.FamilyAbyssCardVision;

namespace Ninja3Worker;

internal sealed partial class FamilyAbyssChallenge
{
    private readonly FamilyAbyssCardVision cardVision = new(assets);
    internal readonly record struct Loadout(bool Mixed, bool Guard, bool Percent);
    private Loadout cardGoal, preparedGoal;
    private bool adventureCards, preparedAtEntrance, useEntranceLoadout, closingCards, triedAutoEquip, triedClear;
    private Card? pickedCard;
    private int pickedSlotX;
    private long cardTransitionUntil, lastCardFrame;
    private Card[]? scrolledFrom, settlingInventory;
    private long stableInventorySince, retryCardInputAt, stockRefillUntil;
    private PageKind lastInputPage;
    private bool slotTapped, finishAfterSlot;
    private Task<bool>? cardPress;
    private bool scrollingBack, firstSwipeRight, fillingShortage, equipSubmitted;
    private readonly List<Card> rejected = [];

    private Loadout DesiredCards(bool open)
    {
        bool mixed = open && floor >= options.CardFloor;
        bool percent = mixed && (options.PercentMode == "floor" ? floor <= options.PercentValue : PercentEnabled());
        return new(mixed, open && remaining is > 0 and < 5, percent);
    }

    private void BeginCards(Loadout goal, bool atEntrance = false)
    {
        cardVision.RequireTemplates();
        cardGoal = goal;
        adventureCards = atEntrance;
        cardMenu = true;
        closingCards = triedAutoEquip = triedClear = scrollingBack = false;
        scrolledFrom = settlingInventory = null;
        lastInputPage = PageKind.Unknown;
        slotTapped = finishAfterSlot = false;
        cardPress = null;
        pickedCard = null;
        fillingShortage = equipSubmitted = false;
        lastCardFrame = stockRefillUntil = 0;
        rejected.Clear();
        request = null;
        nextTap = Qpc.Now + Qpc.Milliseconds(55);
        cardTransitionUntil = Qpc.Now + Qpc.Milliseconds(1200);
    }

    private static bool IsGuard(Kind kind) => kind is Kind.Wind or Kind.Shield;

    // A white Wind Blade takes one purple place when the player has no coloured protection card.
    internal static (int Guard, int Colours, int Percent, int PreferredGuard, int Eligible, int Filled) Fit(Card[] slots, Loadout goal)
    {
        int white = 0, purple = 0, yellow = 0, guards = 0, percent = 0, ordinary = 0;
        bool whiteGuard = false, colouredGuard = false;
        foreach (var card in slots)
        {
            if (card.Quality == Grade.Empty) continue;
            if (card.Quality == Grade.White) white++;
            if (card.Quality == Grade.Purple) purple++;
            if (card.Quality == Grade.Yellow) yellow++;
            if (IsGuard(card.Special))
            {
                guards++;
                whiteGuard |= card.Quality == Grade.White;
                colouredGuard |= card.Quality != Grade.White;
            }
            else if (card.Special == Kind.Percent) percent++;
            else ordinary++;
        }
        bool substitute = goal.Mixed && goal.Guard && whiteGuard && !colouredGuard;
        int colours = goal.Mixed ? Math.Min(purple, substitute ? 4 : 5) + Math.Min(yellow, 1) + (substitute ? 1 : 0) : white;
        int guard = goal.Guard ? Math.Min(guards, 1) : 0;
        int seasonal = goal.Percent ? Math.Min(percent, 1) : 0;
        return (guard, colours, seasonal, guard == 1 && !substitute ? 1 : 0,
            ordinary + guard + seasonal, white + purple + yellow);
    }

    private bool CardPanel(FrameStamp frame, TouchLoop touch)
    {
        var view = cardVision.Read(bgra);
        // Animations and the duplicate-card toast can briefly mask the panel. Don't send those frames to OCR.
        if (view.Page == PageKind.Unknown)
        {
            if (closingCards) return false;
            return Qpc.Now < cardTransitionUntil || !closingCards && Qpc.Now - lastCardFrame < Qpc.Milliseconds(2500);
        }
        lastCardFrame = Qpc.Now;
        bool Tap(int x, int y, int wait = 35)
        {
            // The previous touch can be delivered while the emulator still renders its old page.
            if (view.Page == lastInputPage && view.Page is PageKind.Detail or PageKind.SelectSlot && Qpc.Now < retryCardInputAt)
                return false;
            var receipt = view.Page is PageKind.Detail or PageKind.SelectSlot
                ? new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously) : null;
            if (!new GameScreen(frame, GameScene.Unknown).TapAt(new(x, y), touch, holdMs: 25, pressed: receipt)) return false;
            cardPress = receipt?.Task;
            lastInputPage = view.Page;
            retryCardInputAt = Qpc.Now + Qpc.Milliseconds(1000);
            nextTap = Qpc.Now + Qpc.Milliseconds(wait);
            cardTransitionUntil = Qpc.Now + Qpc.Milliseconds(1000);
            return true;
        }

        if (cardPress is { IsCompletedSuccessfully: true, Result: false })
        {
            if (slotTapped) slotTapped = false;
            else equipSubmitted = false;
            cardPress = null;
        }
        if (view.Page == PageKind.Detail)
        {
            if (!equipSubmitted && !slotTapped && pickedCard.HasValue && view.Action == DetailAction.Equip && Tap(920, 570)) equipSubmitted = true;
            return true;
        }
        if (view.Page == PageKind.SelectSlot)
        {
            if (!slotTapped && equipSubmitted && pickedCard is {} selected && view.Inventory[0].Quality == selected.Quality &&
                view.Inventory[0].Special == selected.Special && Tap(pickedSlotX, 205, finishAfterSlot ? 200 : 35))
                slotTapped = true;
            return true;
        }
        if (view.Page != PageKind.Panel) return false;
        if (closingCards)
        {
            if (Qpc.Now >= retryCardInputAt) Tap(1220, 45);
            return true;
        }
        if (pickedCard is {} picked)
        {
            if (slotTapped)
            {
                pickedCard = null;
                scrolledFrom = null;
                scrollingBack = false;
                progress = Qpc.Now;
                stockRefillUntil = progress + Qpc.Milliseconds(1000);
                if (finishAfterSlot) return Close();
            }
            else if (Qpc.Now < cardTransitionUntil) return true;
            else
            {
                if (equipSubmitted) rejected.Add(picked);
                pickedCard = null;
            }
        }

        if (settlingInventory is not null)
        {
            if (!SameInventory(settlingInventory, view.Inventory))
            {
                settlingInventory = view.Inventory;
                stableInventorySince = Qpc.Now;
                return true;
            }
            // The old page can remain visible for several frames after the finger lifts.
            // Give an unchanged strip time to move before treating it as the end of the bag.
            if (frame.CapturedAt - stableInventorySince < Qpc.Milliseconds(100) ||
                frame.CapturedAt - nextTap < Qpc.Milliseconds(500) &&
                scrolledFrom is { } origin && SameInventory(origin, view.Inventory)) return true;
            settlingInventory = null;
        }

        if (!cardGoal.Mixed && !cardGoal.Guard && !triedClear && !triedAutoEquip &&
            view.Auto == DetailAction.Remove && view.Slots.Count(c => c.Quality != Grade.White) >= 3 &&
            view.Slots.All(c => c.Quality != Grade.Empty))
        {
            triedClear = Tap(1145, 370, 350);
            return true;
        }
        if (!cardGoal.Mixed && !triedAutoEquip && view.Slots.All(c => c.Quality == Grade.Empty) &&
            view.Auto == DetailAction.Equip)
        {
            triedAutoEquip = Tap(1145, 370, 450);
            return true;
        }
        var fit = Fit(view.Slots, cardGoal);
        int guard = cardGoal.Guard ? 1 : 0;
        if (fit != (guard, 6, cardGoal.Percent ? 1 : 0, guard, 6, 6))
        {
            var best = fit;
            int slot = -1;
            Card candidate = default;
            foreach (var card in view.Inventory)
            {
                if (rejected.Any(card.SameArt) || view.Slots.Any(card.SameArt)) continue;
                bool targetColour = cardGoal.Mixed ? card.Quality is Grade.Purple or Grade.Yellow : card.Quality == Grade.White;
                if (!fillingShortage && !targetColour && !(cardGoal.Guard && IsGuard(card.Special))) continue;
                for (int i = 0; i < view.Slots.Length; i++)
                {
                    var before = view.Slots[i];
                    view.Slots[i] = card;
                    var improved = Fit(view.Slots, cardGoal);
                    view.Slots[i] = before;
                    if (improved.CompareTo(fit) <= 0 || improved.CompareTo(best) < 0 ||
                        improved == best && (before.Quality != Grade.Empty || view.Slots[slot].Quality == Grade.Empty))
                        continue;
                    (best, slot, candidate) = (improved, i, card);
                }
            }
            if (slot >= 0)
            {
                if (Tap(candidate.X, 565))
                {
                    equipSubmitted = false;
                    pickedCard = candidate;
                    finishAfterSlot = best.Colours == 6 && best.Guard == guard && best.Percent == (cardGoal.Percent ? 1 : 0) &&
                        best.PreferredGuard == guard && best.Eligible == 6;
                    slotTapped = false;
                    pickedSlotX = view.Slots[slot].X;
                }
                return true;
            }
            // All required slots have been filled. Don't tour the bag to audit an existing loadout.
            if (fit.Colours == 6 && fit.Guard == guard && fit.Percent == (cardGoal.Percent ? 1 : 0) &&
                (fit.PreferredGuard == guard || scrollingBack))
                return Close();
            // The bag animates back in after placement. A useful visible card can be tapped immediately.
            if (view.Inventory.Length == 0 && Qpc.Now < stockRefillUntil) return true;
            bool edge = scrolledFrom is {} previous && SameInventory(previous, view.Inventory);
            if (!edge || !scrollingBack)
            {
                if (edge) scrollingBack = true;
                // Stock runs from yellow on the left to white on the right. Start towards the missing grade,
                // then scan the other direction if the first end has no usable card.
                if (scrolledFrom is null && !scrollingBack)
                {
                    bool needYellow = cardGoal.Mixed && !view.Slots.Any(c => c.Quality == Grade.Yellow);
                    firstSwipeRight = view.Inventory.Length > 0 &&
                        (needYellow && view.Inventory.All(c => c.Quality != Grade.Yellow) ||
                         cardGoal.Mixed && view.Inventory.All(c => c.Quality == Grade.White));
                }
                int from = firstSwipeRight != scrollingBack ? 250 : 1050;
                if (touch.Swipe(frame, new(from, 565), new(1300 - from, 565), durationMs: 210))
                {
                    scrolledFrom = view.Inventory;
                    // Check for two stable observations after the SDK has lifted the finger.
                    settlingInventory = [];
                    nextTap = Qpc.Now + Qpc.Milliseconds(225);
                    stableInventorySince = nextTap;
                }
                return true;
            }
            if (view.Slots.Any(c => c.Quality == Grade.Empty))
            {
                if (fillingShortage)
                    return Close(stockExhausted: true);
                fillingShortage = true;
                scrollingBack = false;
                scrolledFrom = null;
                return true;
            }
        }
        return Close();

        bool Close(bool stockExhausted = false)
        {
            if (!Tap(1220, 45)) return true;
            bool rememberGuard = cardGoal.Guard;
            foreach (var card in view.Slots)
            {
                if (card.Quality == Grade.Empty) continue;
                bool guardCard = IsGuard(card.Special);
                if (guardCard && !rememberGuard) continue;
                battle.RememberCard(rgba, new Rect(card.X - 35, 170, 70, 70), card.Special == Kind.Percent, guardCard);
                if (guardCard) rememberGuard = false;
            }
            closingCards = true;
            preparedFloor = floor ?? 0;
            preparedGoal = cardGoal;
            Report(stockExhausted
                ? $"深渊卡已扫描全部库存，使用 {view.Slots.Count(c => c.Quality != Grade.Empty)}/6 张可装备卡牌继续。"
                : "深渊配卡操作完成。");
            return true;
        }
    }
    private static bool SameInventory(Card[] first, Card[] second)
    {
        if (first.Length != second.Length) return false;
        for (int i = 0; i < first.Length; i++)
            if (Math.Abs(first[i].X - second[i].X) > 2 || !first[i].SameArt(second[i])) return false;
        return true;
    }

}
