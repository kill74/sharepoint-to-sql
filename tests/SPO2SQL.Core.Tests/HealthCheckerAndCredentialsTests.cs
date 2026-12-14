using FluentAssertions;
using SPO2SQL.Security;
using SPO2SQL.SharePoint;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class HealthCheckerTests
{
    [Fact]
    public async Task PerformHealthCheck_NullUserAndEmptySql_ReportsErrorsWithoutNetwork()
    {
        var checker = new HealthChecker { TimeoutSeconds = 5 };

        var result = await checker.PerformHealthCheckAsync(
            spoUser: null!,
            sharePointUrl: "https://contoso.sharepoint.com",
            sqlConnectionString: string.Empty,
            CancellationToken.None);

        result.IsHealthy.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("SPOUser is null"));
        result.Warnings.Should().Contain(w => w.Contains("SQL connection string is empty"));
    }

    [Fact]
    public async Task PerformHealthCheck_EmptySharePointUrl_ReportsConfigErrorWithoutNetwork()
    {
        using var user = new SPOUser("user@contoso.test", "dummy-password");
        var checker = new HealthChecker { TimeoutSeconds = 5 };

        var result = await checker.PerformHealthCheckAsync(
            user, sharePointUrl: string.Empty, sqlConnectionString: string.Empty, CancellationToken.None);

        result.IsHealthy.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("SharePoint URL is not configured"));
    }

    [Fact]
    public async Task PerformHealthCheck_UnreachableSql_ReportsConnectionError()
    {
        using var user = new SPOUser("user@contoso.test", "dummy-password");
        var checker = new HealthChecker { TimeoutSeconds = 5 };

        var result = await checker.PerformHealthCheckAsync(
            user,
            sharePointUrl: string.Empty,
            sqlConnectionString: "Server=nonexistent.invalid;Database=SPO2SQL;Connect Timeout=1;Encrypt=true;TrustServerCertificate=false;",
            CancellationToken.None);

        result.IsHealthy.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Contains("SQL connectivity failed"));
    }
}

public class CredentialProviderTests : IDisposable
{
    private static readonly string[] s_envKeys =
        ["SPO_USERNAME", "SPO_PASSWORD", "SQL_CONNECTION_STRING"];

    public void Dispose()
    {
        foreach (string key in s_envKeys)
        {
            Environment.SetEnvironmentVariable(key, null);
        }

        GC.SuppressFinalize(this);
    }

    [Fact]
    public void EnvCredentialProvider_ReturnsLegacyEnvironmentValues()
    {
        Environment.SetEnvironmentVariable("SPO_USERNAME", "env-user@contoso.test");
        Environment.SetEnvironmentVariable("SPO_PASSWORD", "env-password");
        Environment.SetEnvironmentVariable("SQL_CONNECTION_STRING", "Server=env-sql;Database=X;");

        var credentials = new EnvCredentialProvider().GetCredentials();

        credentials.Should().NotBeNull();
        credentials!.Value.Username.Should().Be("env-user@contoso.test");
        credentials.Value.Password.Should().Be("env-password");
        credentials.Value.SqlConnectionString.Should().Be("Server=env-sql;Database=X;");
    }

    [Fact]
    public void StaticCredentialProvider_ReturnsConfiguredValues()
    {
        var credentials = new StaticCredentialProvider("u", "p", "cs").GetCredentials();

        credentials.Should().NotBeNull();
        credentials!.Value.Username.Should().Be("u");
        credentials.Value.SqlConnectionString.Should().Be("cs");
    }

    [Fact]
    public void DpapiCredentialProvider_OffWindows_ReturnsNullWithoutThrowing()
    {
        var provider = new DpapiCredentialProvider();

        if (!OperatingSystem.IsWindows())
        {
            provider.GetCredentials().Should().BeNull();
        }
        else
        {
            // Fresh CI runners have no credential store file.
            provider.GetCredentials().Should().BeNull();
        }
    }
}

public class WatermarkWindowTests
{
    [Fact]
    public void ComputeIncrementalFrom_SubtractsSafetyOverlap()
    {
        var lastSync = new DateTime(2026, 12, 14, 10, 0, 0, DateTimeKind.Utc);

        SQLInteraction.ComputeIncrementalFrom(lastSync)
            .Should().Be(lastSync.AddMinutes(-5));
        SQLInteraction.IncrementalOverlap.Should().Be(TimeSpan.FromMinutes(5));
    }
}
