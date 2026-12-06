using System.Text.Json;
using BCHealthMonitor.Configuration;
using Microsoft.Extensions.Options;

namespace BCHealthMonitor.Services.Scheduler;

public interface ISchedulerStateStore
{
    PersistedSchedulerState Current { get; }
    PersistedSchedulerState Update(Func<PersistedSchedulerState, PersistedSchedulerState> change);
}

/// <summary>Keeps overrides, the restart log and halt state across monitor restarts (JSON file, atomic replace).</summary>
public sealed class SchedulerStateStore : ISchedulerStateStore
{
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private readonly string? _path;
    private readonly ILogger<SchedulerStateStore> _logger;
    private PersistedSchedulerState _current;

    public SchedulerStateStore(IOptions<HealthMonitorOptions> options, ILogger<SchedulerStateStore> logger)
        : this(ResolvePath(options.Value.BCInstance.SchedulerControl.StateFile), logger) { }

    /// <param name="path">null = in memory only (tests).</param>
    public SchedulerStateStore(string? path, ILogger<SchedulerStateStore> logger)
    {
        _path = path;
        _logger = logger;
        _current = Load();
    }

    /// <summary>Lock-free: the status page reads this on every request and must not wait for a file write.</summary>
    public PersistedSchedulerState Current => Volatile.Read(ref _current);

    public PersistedSchedulerState Update(Func<PersistedSchedulerState, PersistedSchedulerState> change)
    {
        lock (_gate)
        {
            var next = change(_current);
            next = next with { Restarts = next.Restarts.OrderByDescending(r => r).Take(50).ToList() };
            Save(next);
            Volatile.Write(ref _current, next);
            return next;
        }
    }

    private static string ResolvePath(string configured) => string.IsNullOrWhiteSpace(configured)
        ? Path.Combine(AppContext.BaseDirectory, "scheduler-state.json")
        : configured;

    private PersistedSchedulerState Load()
    {
        if (_path == null || !File.Exists(_path))
        {
            return new PersistedSchedulerState();
        }

        try
        {
            return JsonSerializer.Deserialize<PersistedSchedulerState>(File.ReadAllText(_path), Json) ?? new();
        }
        catch (Exception ex) when (ex is JsonException or IOException)
        {
            // A corrupt file must not silently drop a halt: start halted so a person looks at it.
            _logger.LogError(ex, "Could not read scheduler state file {Path}; starting halted", _path);
            return new PersistedSchedulerState { Halted = $"state file {_path} unreadable" };
        }
    }

    private void Save(PersistedSchedulerState state)
    {
        if (_path == null)
        {
            return;
        }

        var tmp = _path + ".tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(state, Json));
        File.Move(tmp, _path, overwrite: true);
    }
}
