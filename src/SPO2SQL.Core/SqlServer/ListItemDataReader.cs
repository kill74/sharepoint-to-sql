using System.Collections;
using System.Data;
using System.Globalization;

namespace SPO2SQL.SqlServer;

/// <summary>
/// Forward-only <see cref="IDataReader"/> over source list items. Feeds
/// <see cref="Microsoft.Data.SqlClient.SqlBulkCopy"/> one row at a time so the
/// whole list does not have to be duplicated into a <see cref="DataTable"/>
/// before the write. The column layout is: Snapshot, SourceItemId, followed by
/// the mapped destination columns in the order supplied by the caller.
/// </summary>
internal sealed class ListItemDataReader : IDataReader
{
    private readonly IReadOnlyList<ISyncItem> _items;
    private readonly (string Column, string Field)[] _fields;
    private readonly DateTime _snapshot;
    private readonly object?[] _values;
    private readonly Type[] _fieldTypes;
    private int _index = -1;
    private bool _closed;

    public ListItemDataReader(
        IReadOnlyList<ISyncItem> items,
        (string Column, string Field)[] fields,
        DateTime snapshot,
        IReadOnlyList<SqlColumn>? columns = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(fields);

        _items = items;
        _fields = fields;
        _snapshot = snapshot;
        _values = new object?[fields.Length + 2];
        _fieldTypes = new Type[fields.Length];
        for (int i = 0; i < fields.Length; i++)
        {
            // Columns and fields are parallel arrays by construction
            // (SQLInteraction.BuildColumns), so the common case is O(1) per
            // field; the name scan remains as a fallback for direct callers.
            _fieldTypes[i] = columns != null && i < columns.Count &&
                string.Equals(columns[i].Name, fields[i].Column, StringComparison.OrdinalIgnoreCase)
                ? MapSqlTypeToClr(columns[i].SqlType)
                : ResolveFieldType(columns, fields[i].Column);
        }
    }

    public int FieldCount => _fields.Length + 2;

    public object GetValue(int i) => _values[i] ?? DBNull.Value;

    public int GetValues(object[] values)
    {
        ArgumentNullException.ThrowIfNull(values);
        int count = Math.Min(values.Length, FieldCount);
        for (int i = 0; i < count; i++)
        {
            values[i] = GetValue(i);
        }

        return count;
    }

    public bool Read()
    {
        if (_closed)
        {
            throw new InvalidOperationException("The reader is closed.");
        }

        if (++_index >= _items.Count)
        {
            return false;
        }

        ISyncItem item = _items[_index];
        _values[0] = _snapshot;
        _values[1] = item.Id;
        for (int i = 0; i < _fields.Length; i++)
        {
            object rawValue = item[_fields[i].Field];
            _values[i + 2] = CoerceValue(
                SQLInteraction.ConvertFieldValue(rawValue), _fieldTypes[i], _fields[i].Column);
        }

        return true;
    }

    public bool NextResult() => false;

    public int Depth => 0;

    public void Close() => _closed = true;

    public bool IsClosed => _closed;

    public int RecordsAffected => -1;

    public void Dispose() => Close();

    public string GetName(int i) => i switch
    {
        0 => SyncColumns.Snapshot,
        1 => SyncColumns.SourceItemId,
        _ => _fields[i - 2].Column
    };

    public int GetOrdinal(string name)
    {
        if (string.Equals(name, SyncColumns.Snapshot, StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        if (string.Equals(name, SyncColumns.SourceItemId, StringComparison.OrdinalIgnoreCase))
        {
            return 1;
        }

        for (int i = 0; i < _fields.Length; i++)
        {
            if (string.Equals(name, _fields[i].Column, StringComparison.OrdinalIgnoreCase))
            {
                return i + 2;
            }
        }

        throw new ArgumentException($"Column '{name}' was not found in the reader schema.", nameof(name));
    }

    public Type GetFieldType(int i) => i switch
    {
        0 => typeof(DateTime),
        1 => typeof(int),
        _ => _fieldTypes[i - 2]
    };

    // Snapshot/SourceItemId keep their fixed types. Mapped fields report the
    // CLR type matching their destination SQL type when the caller supplied
    // columns (letting SqlBulkCopy avoid per-value variant inference), and
    // object otherwise — including sql_variant (Calculated fields), whose
    // runtime values legitimately vary per row.
    public string GetDataTypeName(int i) => i switch
    {
        0 => nameof(DateTime),
        1 => nameof(Int32),
        _ => _fieldTypes[i - 2] == typeof(byte[]) ? "VarBinary" : _fieldTypes[i - 2].Name
    };

    private static Type ResolveFieldType(IReadOnlyList<SqlColumn>? columns, string columnName)
    {
        if (columns == null)
        {
            return typeof(object);
        }

        foreach (SqlColumn column in columns)
        {
            if (string.Equals(column.Name, columnName, StringComparison.OrdinalIgnoreCase))
            {
                return MapSqlTypeToClr(column.SqlType);
            }
        }

        return typeof(object);
    }

    private static Type MapSqlTypeToClr(string? sqlType)
    {
        if (string.IsNullOrWhiteSpace(sqlType))
        {
            return typeof(object);
        }

        string name = SqlSyncStore.NormalizeBaseSqlType(sqlType);

        return name switch
        {
            "bit" => typeof(bool),
            "tinyint" => typeof(byte),
            "smallint" => typeof(short),
            "int" => typeof(int),
            "bigint" => typeof(long),
            "decimal" or "numeric" or "money" or "smallmoney" => typeof(decimal),
            "float" => typeof(double),
            "real" => typeof(float),
            "date" or "datetime" or "datetime2" => typeof(DateTime),
            "datetimeoffset" => typeof(DateTimeOffset),
            "time" => typeof(TimeSpan),
            "uniqueidentifier" => typeof(Guid),
            "char" or "varchar" or "nchar" or "nvarchar" or "text" or "ntext" or "xml" => typeof(string),
            "binary" or "varbinary" or "image" => typeof(byte[]),
            _ => typeof(object)
        };
    }

    /// <summary>Short, surrogate-safe preview of a value for error messages (no full payloads in logs).</summary>
    private static string PreviewValue(object? value)
    {
        string text = value?.ToString() ?? "(null)";
        if (text.Length <= 20)
        {
            return text;
        }

        string head = text[..20];
        return char.IsHighSurrogate(head[^1]) ? head[..^1] + "…" : head + "…";
    }

    /// <summary>
    /// XML datatype overrides can disagree with SharePoint's runtime value
    /// types (e.g. a string "7" for an [int] column). Convert when the value
    /// can be converted safely; otherwise return it unchanged and let
    /// SqlBulkCopy/SQL surface the error, as before typed reporting.
    /// </summary>
    private static object? CoerceValue(object? value, Type targetType, string columnName)
    {
        if (value is null or DBNull || targetType == typeof(object) || targetType.IsInstanceOfType(value))
        {
            return value;
        }

        try
        {
            if (targetType == typeof(string))
            {
                // Never ToString() arbitrary objects/arrays into a text column:
                // that stores type names ("System.String[]") instead of data.
                // MultiChoice arrays are joined upstream in ConvertFieldValue.
                return value is Array
                    ? value
                    : Convert.ToString(value, CultureInfo.InvariantCulture) ?? value;
            }

            if (targetType == typeof(Guid))
            {
                if (value is string text && Guid.TryParse(text, out Guid parsed))
                {
                    return parsed;
                }

                throw new InvalidOperationException(
                    $"Cannot convert value '{PreviewValue(value)}' to Guid for column '{columnName}'.");
            }

            if (targetType == typeof(bool) && value is string boolText)
            {
                if (bool.TryParse(boolText, out bool parsedBool))
                {
                    return parsedBool;
                }

                if (boolText is "1")
                {
                    return true;
                }

                if (boolText is "0")
                {
                    return false;
                }

                throw new InvalidOperationException(
                    $"Cannot convert value '{PreviewValue(value)}' to Boolean for column '{columnName}'.");
            }

            // decimal is not a primitive type in .NET, so it must be listed
            // explicitly: without it a double/string destined for a
            // [decimal]/[money] column falls through unconverted and
            // GetFieldType (which reports decimal) contradicts the runtime
            // value handed to SqlBulkCopy.
            if (targetType.IsPrimitive || targetType == typeof(decimal) ||
                targetType == typeof(DateTime) ||
                targetType == typeof(DateTimeOffset) || targetType == typeof(TimeSpan))
            {
                return Convert.ChangeType(value, targetType, CultureInfo.InvariantCulture) ?? value;
            }
        }
        catch (Exception ex) when (ex is FormatException or InvalidCastException or OverflowException or NotSupportedException)
        {
            // Fail loudly with column context instead of returning a value
            // whose runtime type contradicts GetFieldType (which makes
            // SqlBulkCopy throw a bare InvalidCastException instead).
            throw new InvalidOperationException(
                $"Cannot convert value '{PreviewValue(value)}' ({value?.GetType().Name}) to {targetType.Name} for column '{columnName}'.", ex);
        }

        return value;
    }

    public bool IsDBNull(int i) => _values[i] is null or DBNull;

    public bool GetBoolean(int i) => (bool)GetValue(i);
    public byte GetByte(int i) => (byte)GetValue(i);
    public char GetChar(int i) => (char)GetValue(i);

    public long GetBytes(int i, long fieldOffset, byte[]? buffer, int bufferoffset, int length) =>
        throw new NotSupportedException();

    public long GetChars(int i, long fieldoffset, char[]? buffer, int bufferoffset, int length) =>
        throw new NotSupportedException();

    public IDataReader GetData(int i) => throw new NotSupportedException();
    public string GetString(int i) => (string)GetValue(i);
    public decimal GetDecimal(int i) => (decimal)GetValue(i);
    public double GetDouble(int i) => (double)GetValue(i);
    public float GetFloat(int i) => (float)GetValue(i);
    public Guid GetGuid(int i) => (Guid)GetValue(i);
    public short GetInt16(int i) => (short)GetValue(i);
    public int GetInt32(int i) => (int)GetValue(i);
    public long GetInt64(int i) => (long)GetValue(i);
    public DateTime GetDateTime(int i) => (DateTime)GetValue(i);

    public DataTable? GetSchemaTable() => null;

    public object this[int i] => GetValue(i);
    public object this[string name] => GetValue(GetOrdinal(name));
}
