namespace AL_FluidContinuity;

// Loaded/active Unity objects can still belong to an unfinished native async operation.
internal sealed class HTransition
{
    private int _generation;
    internal bool Entering { get; private set; }
    internal bool Ending { get; private set; }
    internal bool Ready { get; private set; }
    internal bool PendingEnd { get; private set; }
    internal bool Busy => Entering || PendingEnd;
    internal int Begin()
    {
        Entering = true; Ending = PendingEnd = Ready = false;
        return ++_generation;
    }
    internal int End()
    {
        Ending = PendingEnd = true; Entering = Ready = false;
        return ++_generation;
    }
    internal bool CompleteBegin(int ticket)
    {
        if (ticket != _generation || !Entering) return false;
        Entering = false; Ready = true; return true;
    }
    internal bool CompleteEnd(int ticket)
    {
        if (ticket != _generation || !PendingEnd) return false;
        PendingEnd = false; return true;
    }
    internal void Reset()
    {
        ++_generation;
        Entering = Ending = PendingEnd = Ready = false;
    }
}
