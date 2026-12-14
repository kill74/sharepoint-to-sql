using System.Xml;
using SPO2SQL.Logging;
using SPO2SQL.Security;

namespace SPO2SQL.XmlConfig;

/// <summary>
/// Reads the legacy XML file used for list mappings. Credentials are intentionally
/// not read from here; the credential provider chain is the only secret source.
/// </summary>
public static class ConfigurationReader
{
    private static string _configPath = "SPO_to_SQL_config.xml";
    private static string? _sharePointBaseUrlOverride;
    private static readonly object Lock = new();
    private static XmlDocument? _xmlDoc;

    // Parsed views of the (already cached) XML document. The parallel per-list
    // pipeline used to rebuild these dictionaries on every call; cache them and
    // invalidate only when the config path changes. A loaded flag is needed
    // because a cached result may legitimately be null.
    private static Dictionary<string, ListConfiguration>? _listConfigurationsCache;
    private static bool _listConfigurationsCached;
    private static HashSet<string>? _ignoredColumnsCache;
    private static bool _ignoredColumnsCached;
    private static Dictionary<string, ColumnMapping>? _globalSelectedColumnsCache;
    private static bool _globalSelectedColumnsCached;

    /// <summary>Restores default static state. Test hygiene only (statics would
    /// otherwise leak path/override between tests in the same process).</summary>
    internal static void ResetForTests()
    {
        lock (Lock)
        {
            _configPath = "SPO_to_SQL_config.xml";
            _sharePointBaseUrlOverride = null;
            _xmlDoc = null;
            _listConfigurationsCache = null;
            _listConfigurationsCached = false;
            _ignoredColumnsCache = null;
            _ignoredColumnsCached = false;
            _globalSelectedColumnsCache = null;
            _globalSelectedColumnsCached = false;
        }
    }

    public static void SetConfigPath(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);

        Logger.LogDebug($"Setting configuration path to: {path}");
        lock (Lock)
        {
            _configPath = path;
            _xmlDoc = null;
            _listConfigurationsCache = null;
            _listConfigurationsCached = false;
            _ignoredColumnsCache = null;
            _ignoredColumnsCached = false;
            _globalSelectedColumnsCache = null;
            _globalSelectedColumnsCached = false;
        }
    }

    public static void SetSharePointBaseUrl(string baseUrl)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(baseUrl);

        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            throw new ArgumentException("SharePoint base URL must be an absolute HTTP or HTTPS URL.", nameof(baseUrl));
        }

        lock (Lock)
        {
            _sharePointBaseUrlOverride = uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }
    }

    /// <summary>
    /// Adds an entry or throws when the XML repeats a key. Dictionary
    /// indexer assignment would silently drop the earlier entry (a list
    /// could then never sync while the run still exits 0).
    /// </summary>
    private static void AddUnique<T>(Dictionary<string, T> map, string key, T value, string description)
    {
        if (!map.TryAdd(key, value))
        {
            throw new InvalidOperationException(
                $"Duplicate {description} '{key}' in XML configuration; each entry may appear only once.");
        }
    }

    /// <summary>
    /// Strict boolean: true/false (bool.TryParse), 1/0 and yes/no are accepted;
    /// anything else is a configuration error instead of silently defaulting
    /// (a typo like ignore="ture" must never activate a list or sync a column
    /// the operator meant to exclude).
    /// </summary>
    private static bool ParseBoolean(string? value, bool defaultValue)
    {
        if (value == null)
        {
            return defaultValue;
        }

        string trimmed = value.Trim();
        if (bool.TryParse(trimmed, out bool result))
        {
            return result;
        }

        if (trimmed.Equals("1", StringComparison.Ordinal) ||
            trimmed.Equals("yes", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        if (trimmed.Equals("0", StringComparison.Ordinal) ||
            trimmed.Equals("no", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        throw new InvalidOperationException(
            $"Invalid boolean value '{value}' in XML configuration (expected true/false).");
    }

    private static XmlDocument LoadConfig()
    {
        XmlDocument? document = Volatile.Read(ref _xmlDoc);
        if (document != null)
        {
            return document;
        }

        lock (Lock)
        {
            if (_xmlDoc == null)
            {
                try
                {
                    var settings = new XmlReaderSettings
                    {
                        DtdProcessing = DtdProcessing.Prohibit,
                        XmlResolver = null
                    };

                    var loaded = new XmlDocument { XmlResolver = null };
                    using var reader = XmlReader.Create(_configPath, settings);
                    loaded.Load(reader);
                    _xmlDoc = loaded;
                    Logger.LogDebug($"Configuration file loaded successfully from {_configPath}");
                }
                catch (Exception ex)
                {
                    Logger.LogError($"Failed to load configuration file from {_configPath}", ex);
                    throw new InvalidOperationException($"Error loading configuration file: {ex.Message}", ex);
                }
            }

            return _xmlDoc;
        }
    }

    public static Dictionary<string, ColumnMapping>? GetSelectedColumns(string? listName = null)
    {
        XmlDocument document = LoadConfig();

        try
        {
            if (!string.IsNullOrEmpty(listName))
            {
                var listConfigs = GetListConfigurations();
                if (listConfigs != null && listConfigs.TryGetValue(listName, out var listConfig))
                {
                    if (listConfig.Ignore)
                    {
                        Logger.Log(2, "List " + listName + " is configured to be ignored.");
                        return null;
                    }

                    if (listConfig.Columns != null)
                    {
                        Logger.Log(1, "Using specific configuration for list: " + listName);
                        return listConfig.Columns;
                    }
                }
            }

            // Compute under the lock: XmlDocument queries are not
            // thread-safe and parallel lists race here on first use.
            // Re-resolve the document inside the lock so a concurrent
            // SetConfigPath cannot poison the new path's cache with results
            // parsed from the old document.
            lock (Lock)
            {
                if (_globalSelectedColumnsCached)
                {
                    return _globalSelectedColumnsCache;
                }

                document = ReferenceEquals(document, _xmlDoc) ? document : LoadConfig();

                var columnNodes = document.SelectNodes("//Configuration/ReplicationConfiguration/SelectColumns/column");

                Dictionary<string, ColumnMapping>? result = null;
                if (columnNodes == null || columnNodes.Count == 0)
                {
                    Logger.Log(2, "No specific columns configured. All columns will be included.");
                }
                else
                {
                    var columnMappings = new Dictionary<string, ColumnMapping>(StringComparer.OrdinalIgnoreCase);

                    foreach (XmlNode node in columnNodes)
                    {
                        var sourceAttr = node.Attributes?["source"];
                        if (sourceAttr == null)
                        {
                            throw new InvalidOperationException(
                                "Global <column> in XML configuration is missing its required 'source' attribute.");
                        }

                        var destAttr = node.Attributes?["destination"];
                        var ignoreAttr = node.Attributes?["ignore"];
                        var datatypeAttr = node.Attributes?["datatype"];

                        var mapping = new ColumnMapping
                        {
                            Source = sourceAttr.Value,
                            Destination = destAttr?.Value ?? sourceAttr.Value,
                            Ignore = ParseBoolean(ignoreAttr?.Value, false),
                            DataType = datatypeAttr?.Value
                        };

                        AddUnique(columnMappings, mapping.Source, mapping, "column mapping");
                        Logger.Log(1, $"Added column mapping: {mapping.Source} -> {mapping.Destination} (Ignore: {mapping.Ignore})");
                    }

                    result = columnMappings.Count > 0 ? columnMappings : null;
                }

                _globalSelectedColumnsCache = result;
                _globalSelectedColumnsCached = true;
                return result;
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            Logger.LogError("Error reading selected columns configuration", ex);
            throw new InvalidOperationException("Error reading selected columns configuration.", ex);
        }
    }

    public static HashSet<string>? GetIgnoredColumns()
    {
        try
        {
            // Locked compute (see GetSelectedColumns): no concurrent
            // SelectNodes on the shared XmlDocument, no stale-cache stores.
            lock (Lock)
            {
                if (_ignoredColumnsCached)
                {
                    return _ignoredColumnsCache;
                }

                XmlDocument document = LoadConfig();

                HashSet<string>? result;

                var columnNodes = document.SelectNodes("//Configuration/ReplicationConfiguration/GlobalIgnore/Column");

                if (columnNodes == null || columnNodes.Count == 0)
                {
                    Logger.Log(2, "No columns configured to ignore.");
                    result = null;
                }
                else
                {
                    var ignoredColumns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    foreach (XmlNode node in columnNodes)
                    {
                        if (!string.IsNullOrWhiteSpace(node.InnerText))
                        {
                            string columnName = node.InnerText.Trim();
                            ignoredColumns.Add(columnName);
                        }
                    }

                    if (ignoredColumns.Count == 0)
                    {
                        Logger.Log(2, "No valid columns specified to ignore.");
                        result = null;
                    }
                    else
                    {
                        Logger.Log(2, "Total ignored columns: " + ignoredColumns.Count);
                        result = ignoredColumns;
                    }
                }
                _ignoredColumnsCache = result;
                _ignoredColumnsCached = true;
                return result;
            }
        }
        catch (Exception ex) when (ex is not InvalidOperationException)
        {
            Logger.LogError("Error reading ignored columns configuration", ex);
            throw new InvalidOperationException("Error reading ignored columns configuration.", ex);
        }
    }

    public static string GetSqlConnectionString() =>
        CredentialManager.GetSqlConnectionString();

    public static string? GetSharePointBaseUrl()
    {
        lock (Lock)
        {
            if (!string.IsNullOrEmpty(_sharePointBaseUrlOverride))
            {
                return _sharePointBaseUrlOverride;
            }
        }

        try
        {
            XmlDocument document = LoadConfig();
            XmlNode? spNode;
            XmlNode? baseUrlNode;
            lock (Lock)
            {
                spNode = document.SelectSingleNode("//Configuration/SharePoint");
                baseUrlNode = spNode?.SelectSingleNode("BaseUrl");
            }
            if (baseUrlNode == null)
            {
                Logger.LogDebug("SharePoint BaseUrl not configured in XML.");
                return null;
            }

            string baseUrl = baseUrlNode.InnerText.Trim();
            if (string.IsNullOrEmpty(baseUrl))
            {
                Logger.LogDebug("SharePoint BaseUrl is empty in XML.");
                return null;
            }

            Logger.LogDebug($"SharePoint base URL retrieved: {baseUrl}");
            return baseUrl;
        }
        catch (Exception ex)
        {
            Logger.LogDebug($"Error retrieving SharePoint base URL: {ex.Message}");
            return null;
        }
    }

    public static Dictionary<string, ListConfiguration>? GetListConfigurations()
    {
        // Build under the lock (re-entrant for LoadConfig) so parallel list
        // syncs share one parse instead of racing on the XmlDocument.
        lock (Lock)
        {
            if (_listConfigurationsCached)
            {
                return _listConfigurationsCache;
            }

            XmlDocument document = LoadConfig();

            try
            {
                Dictionary<string, ListConfiguration>? result = null;

                var listNodes = document.SelectNodes("//Configuration/ReplicationConfiguration/Lists/List");
                if (listNodes != null && listNodes.Count > 0)
                {
                    var listConfigs = new Dictionary<string, ListConfiguration>(StringComparer.OrdinalIgnoreCase);

                    foreach (XmlNode listNode in listNodes)
                    {
                        var nameAttr = listNode.Attributes?["name"];
                        if (nameAttr == null)
                        {
                            throw new InvalidOperationException(
                                "A <List> element in the XML configuration is missing its required 'name' attribute.");
                        }

                        var contextAttr = listNode.Attributes?["sharepointlist"];
                        var ignoreAttr = listNode.Attributes?["ignore"];

                        var listConfig = new ListConfiguration
                        {
                            Name = nameAttr.Value,
                            SharepointList = contextAttr?.Value ?? string.Empty,
                            Ignore = ParseBoolean(ignoreAttr?.Value, false),
                            Columns = GetListColumns(listNode)
                        };

                        AddUnique(listConfigs, listConfig.Name, listConfig, "list");
                    }

                    result = listConfigs.Count > 0 ? listConfigs : null;
                }

                _listConfigurationsCache = result;
                _listConfigurationsCached = true;
                return result;
            }
            catch (Exception ex) when (ex is not InvalidOperationException)
            {
                Logger.LogError("Error reading list configurations", ex);
                throw new InvalidOperationException("Error reading list configurations.", ex);
            }
        }
    }

    /// <summary>Destination names managed by the synchronizer; user columns may not reuse them.</summary>
    private static readonly HashSet<string> TechnicalColumnNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Snapshot", "SourceItemId", "IsDeleted", "DeletedUtc", "SyncRunId"
    };

    /// <summary>
    /// Validates parsed list configurations semantically (paths present,
    /// no duplicate or technical-column destination names). Returns human
    /// readable errors; an empty list means the configuration is usable.
    /// Called at startup so a broken XML file is a configuration error
    /// (exit 2), never a mid-run surprise.
    /// </summary>
    /// <summary>
    /// Whether a list matches an optional single-list filter (by list name or
    /// site-relative SharePoint path, case-insensitive). Null/whitespace
    /// filters match every list; callers that accept user input validate
    /// emptiness separately (an explicit empty filter must not widen to all).
    /// </summary>
    public static bool MatchesListFilter(ListConfiguration list, string? listFilter) =>
        string.IsNullOrWhiteSpace(listFilter) ||
        string.Equals(list.Name, listFilter, StringComparison.OrdinalIgnoreCase) ||
        string.Equals(list.SharepointList.Trim('/'), listFilter.Trim('/'), StringComparison.OrdinalIgnoreCase);

    public static IReadOnlyList<string> ValidateListConfigurations(
        IReadOnlyDictionary<string, ListConfiguration> configurations)
    {
        ArgumentNullException.ThrowIfNull(configurations);

        var errors = new List<string>();
        foreach ((string key, ListConfiguration list) in configurations)
        {
            if (list.Ignore)
            {
                continue;
            }

            string label = string.IsNullOrWhiteSpace(list.Name) ? key : list.Name;

            if (string.IsNullOrWhiteSpace(list.Name))
            {
                errors.Add($"List '{key}' has an empty name.");
            }

            if (string.IsNullOrWhiteSpace(list.SharepointList))
            {
                errors.Add($"List '{label}' has no 'sharepointlist' path.");
            }

            if (string.IsNullOrEmpty(SPO2SQL.SqlServer.SQLInteraction.ToPascalCase(label, false)))
            {
                errors.Add($"List '{label}' yields an empty SQL table name; rename the list.");
            }

            errors.AddRange(ValidateColumnMappings(list.Columns, $"list '{label}'"));
        }

        return errors;
    }

    /// <summary>Validates one column-mapping set (per-list or global SelectColumns).</summary>
    public static IReadOnlyList<string> ValidateColumnMappings(
        IReadOnlyDictionary<string, ColumnMapping>? mappings,
        string context)
    {
        var errors = new List<string>();
        if (mappings == null)
        {
            return errors;
        }

        foreach ((string key, ColumnMapping mapping) in mappings)
        {
            if (mapping.Ignore)
            {
                continue;
            }

            if (string.IsNullOrWhiteSpace(mapping.Source))
            {
                errors.Add($"Column mapping '{key}' in {context} has an empty source field.");
            }

            if (!string.IsNullOrWhiteSpace(mapping.DataType) &&
                !SPO2SQL.SqlServer.SQLInteraction.IsSupportedConfiguredSqlType(mapping.DataType))
            {
                errors.Add(
                    $"Column mapping '{key}' in {context} has unsupported datatype '{mapping.DataType.Trim()}'; " +
                    "use a supported sized type such as [nvarchar](100), [decimal](18,2) or [nvarchar](MAX).");
            }

            if (string.IsNullOrWhiteSpace(mapping.Destination))
            {
                errors.Add($"Column mapping '{key}' in {context} has an empty destination column.");
            }
            else if (TechnicalColumnNames.Contains(mapping.Destination.Trim()))
            {
                errors.Add(
                    $"Column mapping '{key}' in {context} uses destination '{mapping.Destination.Trim()}', " +
                    "which is managed by the synchronizer.");
            }
        }

        var duplicates = mappings.Values
            .Where(mapping => !mapping.Ignore && !string.IsNullOrWhiteSpace(mapping.Destination))
            .GroupBy(mapping => mapping.Destination.Trim(), StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key);

        foreach (string duplicate in duplicates)
        {
            errors.Add($"Duplicate destination column '{duplicate}' in {context}.");
        }

        return errors;
    }

    private static Dictionary<string, ColumnMapping>? GetListColumns(XmlNode listNode)
    {
        var columnNodes = listNode.SelectNodes(".//Columns/column");
        if (columnNodes == null || columnNodes.Count == 0)
        {
            return null;
        }

        var columnMappings = new Dictionary<string, ColumnMapping>(StringComparer.OrdinalIgnoreCase);

        foreach (XmlNode node in columnNodes)
        {
            var sourceAttr = node.Attributes?["source"];
            if (sourceAttr == null)
            {
                throw new InvalidOperationException(
                    "A <column> element in the XML configuration is missing its required 'source' attribute.");
            }

            var destAttr = node.Attributes?["destination"];
            var ignoreAttr = node.Attributes?["ignore"];
            var datatypeAttr = node.Attributes?["datatype"];

            var mapping = new ColumnMapping
            {
                Source = sourceAttr.Value,
                Destination = destAttr?.Value ?? sourceAttr.Value,
                Ignore = ParseBoolean(ignoreAttr?.Value, false),
                DataType = datatypeAttr?.Value
            };

            AddUnique(columnMappings, mapping.Source, mapping, "column mapping");
        }

        return columnMappings.Count > 0 ? columnMappings : null;
    }
}

public sealed class ColumnMapping
{
    public string Source { get; set; } = string.Empty;
    public string Destination { get; set; } = string.Empty;
    public bool Ignore { get; set; }
    public string? DataType { get; set; }
}

public sealed class ListConfiguration
{
    public string Name { get; set; } = string.Empty;
    public string SharepointList { get; set; } = string.Empty;
    public bool Ignore { get; set; }
    public Dictionary<string, ColumnMapping>? Columns { get; set; }
}
