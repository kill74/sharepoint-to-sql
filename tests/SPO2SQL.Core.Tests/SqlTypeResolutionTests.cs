using FluentAssertions;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SqlTypeResolutionTests
{
    [Theory]
    [InlineData("Text", false, null, "[nvarchar](MAX)")]
    [InlineData("Choice", false, null, "[nvarchar](MAX)")]
    [InlineData("Note", false, null, "[nvarchar](MAX)")]
    [InlineData("Integer", false, null, "[int]")]
    [InlineData("Counter", false, null, "[int]")]
    [InlineData("User", false, null, "[int]")]
    [InlineData("Boolean", false, null, "[bit]")]
    [InlineData("Attachments", false, null, "[bit]")]
    [InlineData("Calculated", false, null, "[sql_variant]")]
    [InlineData("Currency", false, null, "[float]")]
    [InlineData("Number", false, null, "[float]")]
    [InlineData("DateTime", false, null, "[datetime]")]
    [InlineData("Guid", false, null, "[uniqueidentifier]")]
    [InlineData("Lookup", true, null, "[nvarchar](MAX)")]
    [InlineData("Lookup", false, null, "[int]")]
    [InlineData("LookupMulti", false, null, "[nvarchar](MAX)")]
    [InlineData("SomethingNew", false, null, null)]
    [InlineData(null, false, null, null)]
    // Configured datatype wins when valid…
    [InlineData("Text", false, "[bigint]", "[bigint]")]
    [InlineData("Text", false, "[nvarchar](MAX)", "[nvarchar](MAX)")]
    [InlineData("Text", false, "[nvarchar](100)", "[nvarchar](100)")]
    [InlineData("Text", false, "[varchar](8000)", "[varchar](8000)")]
    [InlineData("Number", false, "[decimal](18,2)", "[decimal](18,2)")]
    [InlineData("Number", false, "[decimal](18)", "[decimal](18,0)")]
    // Sized but invalid/out-of-range falls back to the inferred type.
    [InlineData("Text", false, "[nvarchar](99999)", "[nvarchar](MAX)")]
    [InlineData("Number", false, "[decimal](2,5)", "[float]")]
    [InlineData("Text", false, "[int](5)", "[nvarchar](MAX)")]
    // …and an invalid/parameterless configured type falls back to inferred.
    [InlineData("Text", false, "[nvarchar]", "[nvarchar](MAX)")]
    [InlineData("Integer", false, "[not-a-type]", "[int]")]
    public void ResolveSqlType_MapsSharePointTypesAndDatatypeOverrides(
        string? typeAsString, bool fromBaseType, string? datatype, string? expected)
    {
        SQLInteraction.ResolveSqlType(typeAsString, fromBaseType, datatype).Should().Be(expected);
    }
}
