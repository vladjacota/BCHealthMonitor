namespace BCHealthMonitor.Services;

/// <summary>
/// While set, the load-balancer endpoints answer 503 "Draining" so traffic moves to other nodes before BC restarts.
/// </summary>
public interface IDrainState
{
    string? Reason { get; }
    bool IsDraining { get; }
    void Start(string reason);
    void Stop();
}

public sealed class DrainState : IDrainState
{
    private volatile string? _reason;
    public string? Reason => _reason;
    public bool IsDraining => _reason != null;
    public void Start(string reason) => _reason = reason;
    public void Stop() => _reason = null;
}
