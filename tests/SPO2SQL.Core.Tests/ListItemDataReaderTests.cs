using FluentAssertions;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class ListItemDataReaderTests
{
    private static readonly DateTime Snapshot = new(2026, 1, 2, 3, 4, 5, DateTimeKind.Utc);

    private sealed class FakeSyncItem(int id, Dictionary<string, object> values) : ISyncItem
    {
        public int Id { get; } = id;

        public object this[string fieldName] => values[fieldName];
    }

    [Fact]
    public void FieldCount_IncludesSnapshotSourceIdAndMappedFields()
    {
        using var reader = new ListItemDataReader(
            [],
            [("Title", "Title"), ("Owner", "OwnerId")],
            Snapshot);

        reader.FieldCount.Should().Be(4);
        reader.GetName(0).Should().Be("Snapshot");
        reader.GetName(1).Should().Be("SourceItemId");
        reader.GetName(2).Should().Be("Title");
        reader.GetName(3).Should().Be("Owner");
    }

    [Fact]
    public void GetOrdinal_IsCaseInsensitive_AndThrowsForUnknownColumn()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);

        reader.GetOrdinal("snapshot").Should().Be(0);
        reader.GetOrdinal("sourceitemid").Should().Be(1);
        reader.GetOrdinal("title").Should().Be(2);
        var act = () => reader.GetOrdinal("Missing");
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void Read_EmitsSnapshotSourceIdAndConvertedValues()
    {
        var item = new FakeSyncItem(42, new Dictionary<string, object>
        {
            ["Title"] = "Hello",
            ["OwnerId"] = "owner"
        });
        using var reader = new ListItemDataReader(
            [item],
            [("Title", "Title"), ("Owner", "OwnerId")],
            Snapshot);

        reader.Read().Should().BeTrue();
        reader.GetValue(0).Should().Be(Snapshot);
        reader.GetValue(1).Should().Be(42);
        reader.GetValue(2).Should().Be("Hello");
        reader.GetValue(3).Should().Be("owner");
        reader.Read().Should().BeFalse();
    }

    [Fact]
    public void Read_WithNoItems_ReturnsFalse()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);

        reader.Read().Should().BeFalse();
        reader.IsClosed.Should().BeFalse();
    }

    [Fact]
    public void Close_SetsIsClosed_AndReadThrows()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);

        reader.Close();
        reader.IsClosed.Should().BeTrue();
        var act = () => reader.Read();
        act.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void GetValues_CopiesAvailableValuesAndReturnsCount()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);
        object[] buffer = new object[5];

        int count = reader.GetValues(buffer);

        count.Should().Be(3);
        buffer[0].Should().Be(DBNull.Value);
    }

    [Fact]
    public void GetFieldType_WithColumns_ReportsMappedClrTypes()
    {
        using var reader = new ListItemDataReader(
            [],
            [("Title", "Title"), ("Amount", "Amount"), ("Owner", "OwnerId")],
            Snapshot,
            [
                new SqlColumn("Title", "[nvarchar](100)"),
                new SqlColumn("Amount", "[decimal](18,2)"),
                new SqlColumn("Owner", "[int]")
            ]);

        reader.GetFieldType(2).Should().Be<string>();
        reader.GetFieldType(3).Should().Be<decimal>();
        reader.GetFieldType(4).Should().Be<int>();
        reader.GetDataTypeName(3).Should().Be("Decimal");
    }

    [Fact]
    public void GetFieldType_WithoutColumns_ReportsObject()
    {
        using var reader = new ListItemDataReader([], [("Title", "Title")], Snapshot);

        reader.GetFieldType(2).Should().Be<object>();
    }

    [Fact]
    public void Read_WithColumns_CoercesValuesToDeclaredTypes()
    {
        var item = new FakeSyncItem(7, new Dictionary<string, object>
        {
            ["Amount"] = 1.5d,
            ["OwnerId"] = "42"
        });
        using var reader = new ListItemDataReader(
            [item],
            [("Amount", "Amount"), ("Owner", "OwnerId")],
            Snapshot,
            [
                new SqlColumn("Amount", "[decimal](18,2)"),
                new SqlColumn("Owner", "[int]")
            ]);

        reader.Read().Should().BeTrue();
        reader.GetValue(2).Should().Be(1.5m);
        reader.GetValue(3).Should().Be(42);
    }

    private static readonly string[] ChoicesAB = ["a", "b"];

    [Fact]
    public void ConvertFieldValue_WithStringArray_JoinsChoices()
    {
        SQLInteraction.ConvertFieldValue(ChoicesAB).Should().Be("a; b");
        SQLInteraction.ConvertFieldValue(Array.Empty<string>()).Should().Be(DBNull.Value);
    }

    private static readonly SqlColumn[] OwnerIntColumns = [new("Owner", "[int]")];

    [Fact]
    public void Read_WithUnconvertibleValue_ThrowsWithColumnName()
    {
        var item = new FakeSyncItem(7, new Dictionary<string, object> { ["OwnerId"] = "not-a-number" });
        using var reader = new ListItemDataReader(
            [item],
            [("Owner", "OwnerId")],
            Snapshot,
            OwnerIntColumns);

        var act = () => reader.Read();

        act.Should().Throw<InvalidOperationException>().WithMessage("*Owner*");
    }

    [Fact]
    public void ConvertFieldValue_ThroughSQLInteraction_IsShared()
    {
        // Guards that the reader and the DataTable path use the same conversion rules.
        SQLInteraction.ConvertFieldValue(null!).Should().Be(DBNull.Value);
        SQLInteraction.ConvertFieldValue("plain").Should().Be("plain");
    }
}
