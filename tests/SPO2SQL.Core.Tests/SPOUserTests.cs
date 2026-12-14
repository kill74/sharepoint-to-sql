using FluentAssertions;
using SPO2SQL.SharePoint;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SPOUserTests
{
    [Theory]
    [InlineData("https://contoso.sharepoint.com/sites/team", "https://contoso.sharepoint.com/.default")]
    [InlineData("https://CONTOSO.sharepoint.com/sites/team", "https://contoso.sharepoint.com/.default")]
    [InlineData("http://contoso.sharepoint.com/sites/team", "http://contoso.sharepoint.com/.default")]
    public void GetSharePointScope_UsesSchemeAndHostOnly(string siteUrl, string expected)
    {
        SPOUser.GetSharePointScope(siteUrl).Should().Be(expected);
    }

    [Fact]
    public async Task GetAccessTokenAsync_AfterDispose_ThrowsObjectDisposed()
    {
        var user = new SPOUser("user@contoso.test", "dummy-password");
        user.Dispose();

        Func<Task> act = () => user.GetAccessTokenAsync("https://contoso.sharepoint.com");

        await act.Should().ThrowAsync<ObjectDisposedException>();
    }
}
