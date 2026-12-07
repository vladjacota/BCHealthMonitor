namespace BCHealthMonitor.Endpoints;

/// <summary>
/// Throttles the "rejected API key" warning to one per <see cref="Window"/>, counting the rest. Without it, anyone
/// who can reach the port could push every real problem out of get_recent_problems with a burst of bad keys.
/// </summary>
public sealed class RejectedKeyLog(TimeProvider time)
{
    public static readonly TimeSpan Window = TimeSpan.FromMinutes(1);

    private readonly object _gate = new();
    private DateTimeOffset? _lastLogged;
    private int _suppressed;

    /// <summary>True when this rejection should be logged; <paramref name="suppressed"/> = rejections not logged since the last one.</summary>
    public bool ShouldLog(out int suppressed)
    {
        lock (_gate)
        {
            var now = time.GetUtcNow();
            if (_lastLogged is { } last && now - last < Window)
            {
                _suppressed++;
                suppressed = 0;
                return false;
            }

            suppressed = _suppressed;
            _suppressed = 0;
            _lastLogged = now;
            return true;
        }
    }
}
