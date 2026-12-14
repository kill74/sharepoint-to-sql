using FluentAssertions;
using SPO2SQL.XmlConfig;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class ConfigurationValidationTests
{
    private static ListConfiguration List(
        string name = "Activities",
        string path = "Lists/Activities",
        bool ignore = false,
        Dictionary<string, ColumnMapping>? columns = null) => new()
        {
            Name = name,
            SharepointList = path,
            Ignore = ignore,
            Columns = columns
        };

    private static ColumnMapping Column(string source, string destination, bool ignore = false) => new()
    {
        Source = source,
        Destination = destination,
        Ignore = ignore
    };

    [Fact]
    public void ValidateListConfigurations_ValidConfig_HasNoErrors()
    {
        var configs = new Dictionary<string, ListConfiguration>
        {
            ["Activities"] = List(columns: new()
            {
                ["Title"] = Column("Title", "Title"),
                ["Amount"] = Column("Amount", "AmountValue")
            })
        };

        ConfigurationReader.ValidateListConfigurations(configs).Should().BeEmpty();
    }

    [Fact]
    public void ValidateListConfigurations_MissingPath_IsError()
    {
        var configs = new Dictionary<string, ListConfiguration>
        {
            ["Activities"] = List(path: "")
        };

        ConfigurationReader.ValidateListConfigurations(configs)
            .Should().ContainSingle().Which.Should().Contain("sharepointlist");
    }

    [Fact]
    public void ValidateListConfigurations_IgnoredListWithMissingPath_IsNotAnError()
    {
        var configs = new Dictionary<string, ListConfiguration>
        {
            ["Activities"] = List(path: "", ignore: true)
        };

        ConfigurationReader.ValidateListConfigurations(configs).Should().BeEmpty();
    }

    [Fact]
    public void ValidateListConfigurations_DuplicateDestination_IsError()
    {
        var configs = new Dictionary<string, ListConfiguration>
        {
            ["Activities"] = List(columns: new()
            {
                ["Title"] = Column("Title", "Name"),
                ["Label"] = Column("Label", "name")
            })
        };

        ConfigurationReader.ValidateListConfigurations(configs)
            .Should().Contain(error => error.Contains("Duplicate destination"));
    }

    [Fact]
    public void ValidateListConfigurations_TechnicalDestination_IsError()
    {
        var configs = new Dictionary<string, ListConfiguration>
        {
            ["Activities"] = List(columns: new()
            {
                ["Snapshot"] = Column("Snapshot", "Snapshot")
            })
        };

        ConfigurationReader.ValidateListConfigurations(configs)
            .Should().Contain(error => error.Contains("managed by the synchronizer"));
    }

    [Fact]
    public void ValidateColumnMappings_UnsupportedDatatype_IsError()
    {
        var mappings = new Dictionary<string, ColumnMapping>
        {
            ["Amount"] = new ColumnMapping { Source = "Amount", Destination = "Amount", DataType = "[bogus](1)" }
        };

        ConfigurationReader.ValidateColumnMappings(mappings, "list 'Activities'")
            .Should().ContainSingle().Which.Should().Contain("unsupported datatype");
    }

    [Fact]
    public void ValidateColumnMappings_SizedDatatype_Passes()
    {
        var mappings = new Dictionary<string, ColumnMapping>
        {
            ["Amount"] = new ColumnMapping { Source = "Amount", Destination = "Amount", DataType = "[decimal](18,2)" },
            ["Title"] = new ColumnMapping { Source = "Title", Destination = "Title", DataType = "[nvarchar](100)" }
        };

        ConfigurationReader.ValidateColumnMappings(mappings, "list 'Activities'").Should().BeEmpty();
    }

    [Fact]
    public void ValidateColumnMappings_EmptyDestination_IsError()
    {
        var mappings = new Dictionary<string, ColumnMapping>
        {
            ["Title"] = Column("Title", "")
        };

        ConfigurationReader.ValidateColumnMappings(mappings, "list 'Activities'")
            .Should().ContainSingle().Which.Should().Contain("empty destination");
    }

    [Fact]
    public void ValidateColumnMappings_NullMappings_HasNoErrors()
    {
        ConfigurationReader.ValidateColumnMappings(null, "global").Should().BeEmpty();
    }
}
