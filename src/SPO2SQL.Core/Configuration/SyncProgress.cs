namespace SPO2SQL.Configuration;

/// <summary>
/// Point-in-time progress snapshot reported by the synchronizer: how many
/// lists have finished, how many there are in total, and which list is
/// currently syncing (when known). Reported through an optional
/// <see cref="IProgress{T}"/> so hosts can render it however they like
/// (interactive terminal bar, silent no-op in scheduled/logged runs).
/// </summary>
public sealed record SyncProgress(int CompletedLists, int TotalLists, string? ActiveList)
{
    /// <summary>Fraction of lists finished, in [0, 1]. Zero when there are no lists.</summary>
    public double Fraction => TotalLists <= 0
        ? 0
        : Math.Min(1.0, Math.Max(0.0, (double)CompletedLists / TotalLists));
}
