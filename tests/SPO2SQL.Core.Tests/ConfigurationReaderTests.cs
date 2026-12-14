using FluentAssertions;
using SPO2SQL.XmlConfig;
using Xunit;

namespace SPO2SQL.Core.Tests;

[CollectionDefinition("ConfigurationReaderTests", DisableParallelization = true)]
public class ConfigurationReaderTestDefinition
{
}

[Collection("ConfigurationReaderTests")]
public sealed class ConfigurationReaderTests : IDisposable
{
    private readonly string _configPath = Path.Combine(Path.GetTempPath(), $"spo2sql-{Guid.NewGuid():N}.xml");

    public ConfigurationReaderTests()
    {
        File.WriteAllText(_configPath, """
            <Configuration>
              <SharePoint>
                <BaseUrl>https://contoso.sharepoint.com</BaseUrl>
              </SharePoint>
              <ReplicationConfiguration>
                <SelectColumns>
                  <column source="Title" destination="ListItemTitle" />
                  <column source="Hidden" ignore="true" />
                </SelectColumns>
                <GlobalIgnore>
                  <Column>InternalField</Column>
                </GlobalIgnore>
                <Lists>
                  <List name="Activities" sharepointlist="wolf/activities" />
                  <List name="Ignored" sharepointlist="seed/ignored" ignore="true" />
                </Lists>
              </ReplicationConfiguration>
            </Configuration>
            """);

        ConfigurationReader.SetConfigPath(_configPath);
    }

    [Fact]
    public void GetSelectedColumns_UsesMappedDestinationAndIgnoreFlags()
    {
        var columns = ConfigurationReader.GetSelectedColumns("Activities");

        columns.Should().NotBeNull();
        columns!["Title"].Destination.Should().Be("ListItemTitle");
        columns["Hidden"].Ignore.Should().BeTrue();
    }

    [Fact]
    public void GetIgnoredColumns_ReturnsGlobalIgnores()
    {
        var columns = ConfigurationReader.GetIgnoredColumns();

        columns.Should().NotBeNull();
        columns!.Should().Contain("InternalField");
    }

    [Fact]
    public void GetListConfigurations_SkipsIgnoredLists()
    {
        var lists = ConfigurationReader.GetListConfigurations();

        lists.Should().NotBeNull();
        lists!["Activities"].Ignore.Should().BeFalse();
        lists["Ignored"].Ignore.Should().BeTrue();
        lists["Activities"].SharepointList.Should().Be("wolf/activities");
    }

    private void WriteConfig(string xml)
    {
        File.WriteAllText(_configPath, xml);
        ConfigurationReader.SetConfigPath(_configPath);
    }

    [Fact]
    public void GetListConfigurations_DuplicateListName_Throws()
    {
        WriteConfig("""
            <Configuration>
              <ReplicationConfiguration>
                <Lists>
                  <List name="Activities" sharepointlist="Lists/A" />
                  <List name="Activities" sharepointlist="Lists/B" />
                </Lists>
              </ReplicationConfiguration>
            </Configuration>
            """);

        Action act = () => ConfigurationReader.GetListConfigurations();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Duplicate list 'Activities'*");
    }

    [Fact]
    public void GetSelectedColumns_DuplicateGlobalSource_Throws()
    {
        WriteConfig("""
            <Configuration>
              <ReplicationConfiguration>
                <SelectColumns>
                  <column source="Title" />
                  <column source="Title" />
                </SelectColumns>
              </ReplicationConfiguration>
            </Configuration>
            """);

        Action act = () => ConfigurationReader.GetSelectedColumns();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Duplicate column mapping 'Title'*");
    }

    [Fact]
    public void GetListConfigurations_DuplicatePerListSourceDifferentCase_Throws()
    {
        WriteConfig("""
            <Configuration>
              <ReplicationConfiguration>
                <Lists>
                  <List name="Activities" sharepointlist="Lists/A">
                    <Columns>
                      <column source="Title" />
                      <column source="TITLE" />
                    </Columns>
                  </List>
                </Lists>
              </ReplicationConfiguration>
            </Configuration>
            """);

        Action act = () => ConfigurationReader.GetListConfigurations();

        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*Duplicate column mapping*");
    }

    [Fact]
    public void GetSharePointBaseUrl_ReturnsConfiguredOverride()
    {
        ConfigurationReader.SetSharePointBaseUrl("https://override.sharepoint.com/sites/dev");

        ConfigurationReader.GetSharePointBaseUrl().Should().Be("https://override.sharepoint.com");
    }

    public void Dispose()
    {
        File.Delete(_configPath);
        ConfigurationReader.ResetForTests();
    }
}
