using System.Text.RegularExpressions;
using FluentAssertions;
using SPO2SQL.SharePoint;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class CamlQueryBuilderTests
{
    [Fact]
    public void BuildDateRangeQuery_WithValidDates_ReturnsValidCaml()
    {
        var from = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = new DateTime(2024, 12, 31, 23, 59, 59, DateTimeKind.Utc);

        var result = CamlQueryBuilder.BuildDateRangeQuery("Created", from, to);

        result.Should().Contain("<Geq>")
              .And.Contain("<Leq>")
              .And.Contain("<FieldRef Name='Created' />")
              .And.Contain("<And>")
              .And.Contain("<OrderBy>")
              .And.Contain("<FieldRef Name='ID' Ascending='TRUE' />");
    }

    [Fact]
    public void BuildDateRangeQuery_WithUtcDates_DoesNotShiftValues()
    {
        var from = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = CamlQueryBuilder.BuildDateRangeQuery("Modified", from, from.AddHours(1));

        result.Should().Contain("2024-01-01T00:00:00Z")
              .And.Contain("2024-01-01T01:00:00Z");
    }

    [Fact]
    public void BuildDateRangeQuery_WithInvalidRange_ThrowsArgumentException()
    {
        var from = DateTime.UtcNow;
        var to = from.AddDays(-1);

        var act = () => CamlQueryBuilder.BuildDateRangeQuery("Modified", from, to);

        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void EscapeXmlValue_WithSpecialChars_ReturnsEscapedString()
    {
        var result = CamlQueryBuilder.EscapeXmlValue("A&B < C > D \"test\" 'done'");

        result.Should().Be("A&amp;B &lt; C &gt; D &quot;test&quot; &apos;done&apos;");
    }

    [Fact]
    public void BuildDateRangeQuery_WithRowLimitAndViewFields_EmitsPagingAndProjection()
    {
        var from = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        var result = CamlQueryBuilder.BuildDateRangeQuery(
            "Modified", from, from.AddDays(1), rowLimit: 250, viewFields: ["Title", "Amount", "Title"]);

        result.Should().Contain("<RowLimit>250</RowLimit>")
              .And.Contain("<ViewFields>")
              .And.Contain("<FieldRef Name='Title' />")
              .And.Contain("<FieldRef Name='Amount' />");
        Regex.Count(result, Regex.Escape("<FieldRef Name='Title' />")).Should().Be(1);
    }

    [Fact]
    public void BuildDateRangeQuery_WithNonPositiveRowLimit_ThrowsArgumentException()
    {
        var from = DateTime.UtcNow;

        var act = () => CamlQueryBuilder.BuildDateRangeQuery("Modified", from, from.AddDays(1), rowLimit: 0);

        act.Should().Throw<ArgumentException>().WithParameterName("rowLimit");
    }

    [Fact]
    public void BuildAllItemsQuery_WithViewFields_ReturnsRowLimitAndProjection()
    {
        var result = CamlQueryBuilder.BuildAllItemsQuery(500, ["Title", "Amount"]);

        result.Should().Contain("<View>")
              .And.Contain("<OrderBy>")
              .And.Contain("<FieldRef Name='ID' Ascending='TRUE' />")
              .And.Contain("<ViewFields>")
              .And.Contain("<FieldRef Name='Title' />")
              .And.Contain("<RowLimit>500</RowLimit>");
    }

    [Fact]
    public void BuildAllItemsQuery_WithoutViewFields_StillOrdersByIdForStablePaging()
    {
        // The no-column-mapping full-sync path must still pin OrderBy ID:
        // without it, position-token paging can skip items between pages.
        var result = CamlQueryBuilder.BuildAllItemsQuery(500);

        result.Should().Contain("<OrderBy>")
              .And.Contain("<FieldRef Name='ID' Ascending='TRUE' />")
              .And.Contain("<RowLimit>500</RowLimit>");
        result.Should().NotContain("<ViewFields>");
    }

    [Fact]
    public void BuildAllItemsQuery_WithNonPositiveRowLimit_ThrowsArgumentException()
    {
        var act = () => CamlQueryBuilder.BuildAllItemsQuery(0);

        act.Should().Throw<ArgumentException>().WithParameterName("rowLimit");
    }
}
