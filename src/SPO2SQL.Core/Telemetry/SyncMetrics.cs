using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Reflection;
using SPO2SQL.SharePoint;

namespace SPO2SQL.Telemetry;

/// <summary>
/// OpenTelemetry instruments for the synchronization pipeline. The host subscribes
/// to the <see cref="MeterName"/> meter and exports it when metrics are enabled.
/// </summary>
public static class SyncMetrics
{
    public const string MeterName = "SPO2SQL";

    /// <summary>Assembly informational version (single source: Directory.Build.props / publish stamp).</summary>
    public static readonly string Version =
        typeof(SyncMetrics).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
            ?.Split('+', 2)[0]
        ?? "2.2.0";

    private static readonly ConcurrentDictionary<string, double> s_checkpointAges =
        new(StringComparer.OrdinalIgnoreCase);

    private static readonly Meter Meter = new(MeterName, Version);

    private static readonly Counter<int> ListsSynced =
        Meter.CreateCounter<int>("spo2sql.lists.synced", description: "Lists processed successfully");

    private static readonly Counter<int> ListsFailed =
        Meter.CreateCounter<int>("spo2sql.lists.failed", description: "Lists that failed to synchronize");

    private static readonly Counter<int> ListsLockHeld =
        Meter.CreateCounter<int>("spo2sql.lists.lockheld", description: "Lists skipped because another run held their lock");

    private static readonly Counter<int> ItemsProcessed =
        Meter.CreateCounter<int>("spo2sql.items.processed", unit: "items", description: "Items read from SharePoint");

    private static readonly Counter<int> ItemsSucceeded =
        Meter.CreateCounter<int>("spo2sql.items.succeeded", unit: "items", description: "Items written to SQL Server");

    private static readonly Counter<int> ItemsFailed =
        Meter.CreateCounter<int>("spo2sql.items.failed", unit: "items", description: "Items that failed to be written");

    private static readonly Histogram<double> SyncDuration =
        Meter.CreateHistogram<double>("spo2sql.sync.duration", unit: "s", description: "Duration of a list synchronization");

    private static readonly ObservableGauge<double> CheckpointAge = Meter.CreateObservableGauge(
        "spo2sql.checkpoint.age",
        () => s_checkpointAges.Select(kv => new Measurement<double>(kv.Value, new KeyValuePair<string, object?>("spo2sql.list", kv.Key))),
        unit: "s",
        description: "Seconds since each list's last successful checkpoint (primary freshness signal)");

    public static void Record(OperationStatistics statistics, string listName, bool incremental)
    {
        TagList tags = CreateTags(listName, incremental);

        ListsSynced.Add(1, tags);
        ItemsProcessed.Add(statistics.TotalItemsProcessed, tags);
        ItemsSucceeded.Add(statistics.SuccessfulUpdates, tags);
        ItemsFailed.Add(statistics.FailedUpdates, tags);
        SyncDuration.Record(statistics.Duration.TotalSeconds, tags);
    }

    /// <summary>Records a failed list synchronization (failure counter + duration).</summary>
    public static void RecordFailure(OperationStatistics statistics, string listName, bool incremental)
    {
        TagList tags = CreateTags(listName, incremental);

        ListsFailed.Add(1, tags);
        ItemsProcessed.Add(statistics.TotalItemsProcessed, tags);
        ItemsFailed.Add(statistics.FailedUpdates, tags);
        SyncDuration.Record(statistics.Duration.TotalSeconds, tags);
    }

    /// <summary>Records lists skipped because another run held their lock (not failures of this run).</summary>
    public static void RecordLockHeld(int count)
    {
        if (count > 0)
        {
            ListsLockHeld.Add(count);
        }
    }

    /// <summary>Publishes the age of a list's persisted checkpoint for the freshness gauge.</summary>
    public static void SetCheckpointAge(string listName, TimeSpan age)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(listName);
        s_checkpointAges[listName] = Math.Max(0, age.TotalSeconds);
    }

    private static TagList CreateTags(string listName, bool incremental) => new()
    {
        { "spo2sql.list", listName },
        { "spo2sql.mode", incremental ? "incremental" : "full" }
    };
}
