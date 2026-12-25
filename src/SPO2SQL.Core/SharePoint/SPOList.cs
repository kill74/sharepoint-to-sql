using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;

namespace SPO2SQL.SharePoint;

public class SPOList : Context
{
    private List? _list;
    private string? _camlQueryViewXml;
    private RetryPolicy? _retryPolicy;
    private int _pageEnumerationActive;

    /// <summary>
    /// Number of SharePoint items requested per page. Bound to
    /// Sql:SharePointPageSize (falling back to Sql:BatchSize).
    /// </summary>
    public int PageSize { get; set; } = 500;

    public string Name { get; set; } = string.Empty;

    /// <summary>Fields of the list, populated by <see cref="LoadListMetadataAsync"/>.</summary>
    public FieldCollection Fields { get; set; } = null!;

    /// <summary>
    /// Internal field names the caller actually consumes (e.g. the mapped SQL
    /// columns). When set, paging requests only these fields via CAML
    /// ViewFields — intersected with the list's real fields before use, so a
    /// stale name in configuration cannot break the read. Null = all fields.
    /// </summary>
    public IReadOnlyList<string>? RequestedFieldInternalNames { get; set; }

    /// <summary>
    /// When set, read only items whose
    /// Modified falls in this inclusive UTC range instead of the whole list.
    /// </summary>
    public DateTime? IncrementalFromUtc { get; set; }

    public DateTime? IncrementalToUtc { get; set; }

    /// <summary>Retries per SharePoint page request before giving up on the page.</summary>
    public int MaxRetries { get; set; } = 3;

    public int InitialRetryDelayMs { get; set; } = 1000;

    /// <summary>
    /// Loads the list object and its fields and prepares the paging query.
    /// Call this before <see cref="ReadPagesAsync"/>.
    /// </summary>
    public async Task LoadListMetadataAsync(CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            throw new InvalidOperationException("List 'Name' property must be set before calling LoadListMetadataAsync().");
        }

        Logger.Log(2, $"Building list '{Name}' from site '{Site}'");

        if (web == null)
        {
            await BuildContextAsync(cancellationToken).ConfigureAwait(false);
        }

        _list = (web ?? throw new InvalidOperationException("SharePoint context is not initialized."))
            .Lists.GetByTitle(Name);
        Fields = _list.Fields;

        // Retry per request (not per whole-list build): a transient failure
        // on page N must not re-read pages 0..N-1.
        _retryPolicy = new RetryPolicy(MaxRetries, InitialRetryDelayMs);

        // Queue the loads once; retries re-execute the same pending batch
        // instead of queueing duplicate Load actions on every attempt.
        Ctx.Load(_list);
        Ctx.Load(Fields);
        await _retryPolicy.ExecuteWithRetryAsync(
            () => ExecuteQueryAsync(cancellationToken),
            cancellationToken,
            $"Load list '{Name}' metadata").ConfigureAwait(false);

        // Fields are known now, so the paging query can be restricted to
        // the fields the caller consumes (see BuildCamlQuery). Only the XML
        // is retained: each enumeration builds a fresh CamlQuery so a retry
        // of the whole read restarts from the first page instead of resuming
        // mid-list.
        _camlQueryViewXml = BuildCamlQuery().ViewXml;
    }

    /// <summary>
    /// Streams the list one page at a time. Each enumeration starts again
    /// from the first page. Requires <see cref="LoadListMetadataAsync"/> first.
    /// </summary>
    public async IAsyncEnumerable<List<ListItem>> ReadPagesAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        if (_list == null || _camlQueryViewXml == null || _retryPolicy == null)
        {
            throw new InvalidOperationException(
                "LoadListMetadataAsync must complete before ReadPagesAsync.");
        }

        if (Interlocked.Exchange(ref _pageEnumerationActive, 1) != 0)
        {
            throw new InvalidOperationException(
                $"List '{Name}' already has an active page enumeration; concurrent enumerations would interleave loads on one CSOM context.");
        }

        try
        {
            var camlQuery = new CamlQuery { ViewXml = _camlQueryViewXml };
            string? lastPosition = null;

            do
            {
                cancellationToken.ThrowIfCancellationRequested();

                ListItemCollection page = _list.GetItems(camlQuery);

                Ctx.Load(page);
                await _retryPolicy.ExecuteWithRetryAsync(
                    () => ExecuteQueryAsync(cancellationToken),
                    cancellationToken,
                    $"Load page of list '{Name}'").ConfigureAwait(false);

                string? position = page.ListItemCollectionPosition?.PagingInfo;
                if (position != null && string.Equals(position, lastPosition, StringComparison.Ordinal))
                {
                    throw new InvalidOperationException(
                        $"SharePoint paging for list '{Name}' returned the same position twice; aborting to avoid an infinite read loop.");
                }

                lastPosition = position;
                camlQuery.ListItemCollectionPosition = page.ListItemCollectionPosition;

                yield return new List<ListItem>(page);
            }
            while (camlQuery.ListItemCollectionPosition != null);
        }
        finally
        {
            Volatile.Write(ref _pageEnumerationActive, 0);
        }
    }

    private CamlQuery BuildCamlQuery()
    {
        IReadOnlyList<string>? viewFields = GetEffectiveViewFields();

        if (IncrementalFromUtc.HasValue)
        {
            return new CamlQuery
            {
                ViewXml = CamlQueryBuilder.BuildDateRangeQuery(
                    "Modified",
                    IncrementalFromUtc.Value,
                    IncrementalToUtc ?? DateTime.UtcNow,
                    PageSize,
                    viewFields)
            };
        }

        // Route the no-mapping case through the same builder as the mapped
        // case: CreateAllItemsQuery emits no <OrderBy>, and without the
        // OrderBy ID pin, position-token paging can skip items between pages
        // (a skipped item in a full sync would be soft-deleted as absent).
        return new CamlQuery { ViewXml = CamlQueryBuilder.BuildAllItemsQuery(PageSize, viewFields) };
    }

    /// <summary>
    /// Requested fields intersected with the list's actual fields (using the
    /// field's real internal name). Returns null — meaning "fetch all fields" —
    /// when nothing was requested or no requested name matches a real field,
    /// so stale configuration degrades to the previous behaviour instead of
    /// failing the read.
    /// </summary>
    private List<string>? GetEffectiveViewFields()
    {
        if (RequestedFieldInternalNames == null || RequestedFieldInternalNames.Count == 0)
        {
            return null;
        }

        var actual = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (Field field in Fields)
        {
            actual[field.InternalName] = field.InternalName;
        }

        var effective = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string requested in RequestedFieldInternalNames)
        {
            if (!string.IsNullOrWhiteSpace(requested) &&
                actual.TryGetValue(requested, out string? actualName) &&
                seen.Add(actualName))
            {
                effective.Add(actualName);
            }
        }

        return effective.Count > 0 ? effective : null;
    }


}
