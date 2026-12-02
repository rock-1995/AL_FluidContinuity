namespace AL_FluidContinuity;

// Observe committed save data, including time changes that bypass IncrementTimeZone.
internal sealed class TimeObserver
{
    internal enum Change { None, Save, Time }
    private long _save;
    private int _zone;
    internal Change Observe(long save, int zone)
    {
        if (save == 0) return Change.None;
        var change = _save == 0 ? Change.None : _save != save ? Change.Save : _zone != zone ? Change.Time : Change.None;
        _save = save; _zone = zone;
        return change;
    }
    internal void Reset() { _save = 0; }
}
