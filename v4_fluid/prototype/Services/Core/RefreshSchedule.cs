namespace CCMonitor.V4.Prototype.Services.Core;

/// <summary>Monotonic elapsed time from the last accepted full refresh. After sleep,
/// dispatch just one query and rebase rather than replaying missed intervals.</summary>
internal sealed class RefreshSchedule(long startMs)
{
    private long _lastDispatchMs = startMs;

    internal static int Normalize(int minutes) => minutes is 5 or 20 or 60 ? minutes : 20;

    internal void Mark(long nowMs) => _lastDispatchMs = nowMs;

    internal bool IsDue(long nowMs, int minutes)
        => nowMs - _lastDispatchMs >= Normalize(minutes) * 60_000L;
}
