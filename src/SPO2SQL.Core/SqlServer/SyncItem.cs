namespace SPO2SQL.SqlServer;

/// <summary>
/// Minimal view over a source item consumed by <see cref="ListItemDataReader"/>.
/// Keeps the SQL writer independent of CSOM and lets row conversion be tested
/// without a SharePoint context.
/// </summary>
internal interface ISyncItem
{
    /// <summary>Stable identifier of the item within its source list.</summary>
    int Id { get; }

    /// <summary>Raw field value by SharePoint internal name.</summary>
    object this[string fieldName] { get; }
}

/// <summary>Adapts a CSOM <see cref="Microsoft.SharePoint.Client.ListItem"/> to <see cref="ISyncItem"/>.</summary>
internal sealed class ListItemSyncItem : ISyncItem
{
    private readonly Microsoft.SharePoint.Client.ListItem _item;

    public ListItemSyncItem(Microsoft.SharePoint.Client.ListItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        _item = item;
    }

    public int Id => _item.Id;

    public object this[string fieldName] => _item[fieldName];
}

/// <summary>Names of the technical destination columns managed by the synchronizer.</summary>
internal static class SyncColumns
{
    public const string Snapshot = "Snapshot";
    public const string SourceItemId = "SourceItemId";
    public const string IsDeleted = "IsDeleted";
    public const string DeletedUtc = "DeletedUtc";
    public const string SyncRunId = "SyncRunId";
}
