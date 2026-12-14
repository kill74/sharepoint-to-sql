using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace SPO2SQL.SharePoint;

public static class CamlQueryBuilder
{
    public static string BuildDateRangeQuery(
        string fieldName,
        DateTime from,
        DateTime to,
        int? rowLimit = null,
        IEnumerable<string>? viewFields = null)
    {
        if (string.IsNullOrWhiteSpace(fieldName))
        {
            throw new ArgumentException("Field name cannot be empty.", nameof(fieldName));
        }

        if (to < from)
        {
            throw new ArgumentException("'to' date must be greater than or equal to 'from' date.");
        }

        if (rowLimit.HasValue && rowLimit.Value <= 0)
        {
            throw new ArgumentException("'rowLimit' must be greater than 0.", nameof(rowLimit));
        }

        var fromValue = EscapeXmlValue(from.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));
        var toValue = EscapeXmlValue(to.ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture));

        string viewFieldsXml = BuildViewFieldsXml(viewFields);
        string rowLimitXml = rowLimit.HasValue ? $"    <RowLimit>{rowLimit.Value}</RowLimit>\n" : string.Empty;

        return $@"<View>
    <Query>
        <Where>
            <And>
                <Geq>
                    <FieldRef Name='{EscapeXmlValue(fieldName)}' />
                    <Value Type='DateTime' IncludeTimeValue='TRUE'>{fromValue}</Value>
                </Geq>
                <Leq>
                    <FieldRef Name='{EscapeXmlValue(fieldName)}' />
                    <Value Type='DateTime' IncludeTimeValue='TRUE'>{toValue}</Value>
                </Leq>
            </And>
        </Where>
        <OrderBy>
            <FieldRef Name='ID' Ascending='TRUE' />
        </OrderBy>
    </Query>
{viewFieldsXml}{rowLimitXml}</View>";
    }

    /// <summary>
    /// Full-list query with an explicit page size and, optionally, only the
    /// requested fields. Restricting ViewFields avoids paying the payload cost
    /// of every field on the list for values that are never written to SQL.
    /// </summary>
    public static string BuildAllItemsQuery(int rowLimit, IEnumerable<string>? viewFields = null)
    {
        if (rowLimit <= 0)
        {
            throw new ArgumentException("'rowLimit' must be greater than 0.", nameof(rowLimit));
        }

        string viewFieldsXml = BuildViewFieldsXml(viewFields);

        // OrderBy ID pins a unique, stable sort order for position-token
        // paging; without it, concurrent edits between pages can skip or
        // duplicate items (a skipped item in a full sync would be
        // soft-deleted as if absent).
        return $@"<View>
    <Query>
        <OrderBy>
            <FieldRef Name='ID' Ascending='TRUE' />
        </OrderBy>
    </Query>
{viewFieldsXml}    <RowLimit>{rowLimit}</RowLimit>
</View>";
    }

    private static string BuildViewFieldsXml(IEnumerable<string>? viewFields)
    {
        if (viewFields == null)
        {
            return string.Empty;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<string>();
        foreach (string field in viewFields)
        {
            if (!string.IsNullOrWhiteSpace(field) && seen.Add(field.Trim()))
            {
                refs.Add($"<FieldRef Name='{EscapeXmlValue(field.Trim())}' />");
            }
        }

        return refs.Count == 0
            ? string.Empty
            : $"    <ViewFields>{string.Concat(refs)}</ViewFields>\n";
    }

    internal static string EscapeXmlValue(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return value;
        }

        return value
            .Replace("&", "&amp;")
            .Replace("<", "&lt;")
            .Replace(">", "&gt;")
            .Replace("\"", "&quot;")
            .Replace("'", "&apos;");
    }


}
