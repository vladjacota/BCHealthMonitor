namespace BCHealthMonitor.Services.Probing;

public interface IHealthSnapshotStore
{
    HealthSnapshot Current { get; }
    HealthSnapshot Update(Func<HealthSnapshot, HealthSnapshot> change);
}

/// <summary>Holds the latest probe results. Readers never block; each tier replaces its part atomically.</summary>
public sealed class HealthSnapshotStore : IHealthSnapshotStore
{
    private readonly object _gate = new();
    private HealthSnapshot _current = HealthSnapshot.Empty;

    public HealthSnapshot Current => Volatile.Read(ref _current);

    public HealthSnapshot Update(Func<HealthSnapshot, HealthSnapshot> change)
    {
        lock (_gate)
        {
            var next = change(_current);
            Volatile.Write(ref _current, next);
            return next;
        }
    }
}
