namespace BCHealthMonitor.Services;

public enum InstanceListSource
{
    /// <summary>[Server Instance] is in the same database as [Active Session] (single tenant).</summary>
    SameDatabase,
    /// <summary>Multitenant: [Server Instance] is read from the application database.</summary>
    ApplicationDatabase,
    /// <summary>Multitenant without BCInstance.ApplicationDatabase configured: filter by name/computer only.</summary>
    Unavailable
}

public readonly record struct InstanceListTarget(InstanceListSource Source, string? Database);

/// <summary>
/// SQL for counting this node's sessions in [Active Session].
/// [Active Session] holds rows of every service tier that shares the database, and rows of crashed or deleted
/// instances can stay behind, so counts are filtered by instance name + computer, and (when known) by the IDs of
/// instances that are registered as running in [Server Instance].
/// </summary>
public static class ActiveSessionQuery
{
    /// <summary>[Server Instance].[Status]: 0 = started (running), 1 = stopped (observed on BC 14-28).</summary>
    public const string RunningInstanceIdsSql = """
        SELECT [Server Instance ID]
        FROM [dbo].[Server Instance]
        WHERE [Server Instance Name] = @instance
          AND [Server Computer Name] = @computer
          AND [Status] = 0
        """;

    /// <summary>Other nodes of the same instance registered as running (farm check before a restart).</summary>
    public const string OtherRunningNodesSql = """
        SELECT COUNT(*)
        FROM [dbo].[Server Instance]
        WHERE [Server Instance Name] = @instance
          AND [Server Computer Name] <> @computer
          AND [Status] = 0
        """;

    /// <summary>
    /// Builds the per-node count query. <paramref name="runningInstanceIdCount"/> is null when the running
    /// instance list is unavailable; 0 means the list is known and empty, so no query is needed (returns null).
    /// Parameters: @instance, @computer and @id0..@idN-1.
    /// </summary>
    public static string? BuildCountSql(int? runningInstanceIdCount)
    {
        if (runningInstanceIdCount == 0)
        {
            return null;
        }

        var idFilter = runningInstanceIdCount is int n
            ? $"\n  AND [Server Instance ID] IN ({string.Join(", ", Enumerable.Range(0, n).Select(i => $"@id{i}"))})"
            : "";

        return $"""
            SELECT [Client Type], COUNT(*) AS SessionCount
            FROM [dbo].[Active Session]
            WHERE [Server Instance Name] = @instance
              AND [Server Computer Name] = @computer{idFilter}
            GROUP BY [Client Type]
            """;
    }

    public static InstanceListTarget ResolveInstanceListDatabase(IReadOnlyCollection<string> tenantDatabases, string applicationDatabase)
    {
        if (tenantDatabases.Count == 0)
        {
            return new(InstanceListSource.SameDatabase, null);
        }

        return string.IsNullOrWhiteSpace(applicationDatabase)
            ? new(InstanceListSource.Unavailable, null)
            : new(InstanceListSource.ApplicationDatabase, applicationDatabase.Trim());
    }

    public static string ResolveComputerName(string configured, string machineName) =>
        string.IsNullOrWhiteSpace(configured) ? machineName : configured.Trim();
}
