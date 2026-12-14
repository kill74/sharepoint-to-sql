using FluentAssertions;
using SPO2SQL.Configuration;
using SPO2SQL.SharePoint;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SPOUserFactoryTests
{
    private static SyncSettings LegacySettings(bool allowLegacy) => new()
    {
        SiteUrl = "https://contoso.sharepoint.com",
        SqlConnectionString = "Server=sql01;Database=SPO2SQL;",
        Username = "user@contoso.test",
        Password = "dummy",
        AllowLegacyAuthentication = allowLegacy
    };

    [Fact]
    public void Create_LegacyWithoutOptIn_Throws()
    {
        Action act = () => SPOUserFactory.Create(LegacySettings(allowLegacy: false));

        act.Should().Throw<InvalidOperationException>().WithMessage("*AllowLegacyAuthentication*");
    }

    [Fact]
    public void Create_LegacyWithOptIn_Succeeds()
    {
        using var user = SPOUserFactory.Create(LegacySettings(allowLegacy: true));

        user.Username.Should().Be("user@contoso.test");
    }
}
