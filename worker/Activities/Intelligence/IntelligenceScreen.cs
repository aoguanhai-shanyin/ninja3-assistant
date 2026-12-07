using OpenCvSharp;

namespace Ninja3Worker;

internal enum IntelligencePhase { Unconfirmed, Lobby, DailyTasks, DailyReward, Matching, Placement, Prepared, Combat, Score }

internal enum CardSlotState { Unknown, Empty, Known }

internal readonly record struct IntelligenceSlot(CardSlotState State, string? Card = null, ScreenPoint? Place = null);

internal readonly record struct IntelligenceScreen(FrameStamp Frame, IntelligencePhase Phase, int? Round = null,
    IntelligenceSlot[]? Board = null, IntelligenceSlot[]? Shop = null, int? SelectedShop = null,
    ScreenPoint? Start = null, ScreenPoint? Ready = null, ScreenPoint? Confirm = null, ScreenPoint? Refresh = null)
{
    public ScreenPoint OpenDailyTasks => new(866, 51);
    public ScreenPoint CloseDailyTasks => new(1120, 111);
    public ScreenPoint ReturnToHall => new(50, 45);
    public ScreenPoint RefreshShop => new(1115, 535);

    public bool SelectCard(int slot, TouchLoop touch)
    {
        if (Phase != IntelligencePhase.Placement || Shop is null ||
            (uint)slot >= (uint)Shop.Length || Shop[slot].State != CardSlotState.Known)
            return false;
        Rect box = IntelligencePortraits.Slots[slot + 9];
        return Tap(new(box.X + box.Width / 2, box.Y + box.Height / 2), touch);
    }

    public bool PlaceSelectedCard(int shop, int cell, TouchLoop touch) =>
        Phase == IntelligencePhase.Placement && SelectedShop == shop && Board is not null &&
        (uint)cell < (uint)Board.Length && Board[cell] is { State: CardSlotState.Empty, Place: { } point } &&
        Tap(point, touch);

    public bool Tap(ScreenPoint point, TouchLoop touch) => new GameScreen(Frame, GameScene.Unknown).TapAt(point, touch);
}
