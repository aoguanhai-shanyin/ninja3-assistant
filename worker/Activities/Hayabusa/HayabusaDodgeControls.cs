namespace Ninja3Worker;

internal readonly record struct HayabusaDodgeControls(bool RightUp)
{
    public HayabusaAdvice DodgeMove(HayabusaMove move)
    {
        bool right = move is HayabusaMove.Jump or HayabusaMove.FlipUp;
        if (right) move = RightUp ? HayabusaMove.FlipUp : HayabusaMove.Jump;
        return new(move, right ? new(1090, 630) : new(190, 630));
    }
}
