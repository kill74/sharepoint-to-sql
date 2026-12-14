using FluentAssertions;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class AuthenticationModeTests
{
    [Fact]
    public void ValidateAuthenticationMode_AppOnlyAlwaysAllowed()
    {
        Application.ValidateAuthenticationMode(hasAppOnlyAuth: true, allowLegacyAuthentication: false)
            .Should().BeNull();
        Application.ValidateAuthenticationMode(hasAppOnlyAuth: true, allowLegacyAuthentication: true)
            .Should().BeNull();
    }

    [Fact]
    public void ValidateAuthenticationMode_LegacyRequiresExplicitOptIn()
    {
        Application.ValidateAuthenticationMode(hasAppOnlyAuth: false, allowLegacyAuthentication: false)
            .Should().NotBeNull()
            .And.Contain("AllowLegacyAuthentication=true");
    }

    [Fact]
    public void ValidateAuthenticationMode_LegacyAllowedWhenOptedIn()
    {
        Application.ValidateAuthenticationMode(hasAppOnlyAuth: false, allowLegacyAuthentication: true)
            .Should().BeNull();
    }
}
