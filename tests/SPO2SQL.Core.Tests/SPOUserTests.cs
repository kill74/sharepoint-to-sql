using FluentAssertions;
using SPO2SQL.SharePoint;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SPOUserTests
{
    [Fact]
    public void GetSharePointScope_UsesSchemeAndHostOnly()
    {
        SPOUser.GetSharePointScope("https://contoso.sharepoint.com/sites/team")
            .Should().Be("https://contoso.sharepoint.com/.default");
    }
}
