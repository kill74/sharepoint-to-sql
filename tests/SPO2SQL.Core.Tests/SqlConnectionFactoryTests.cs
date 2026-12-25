using Azure.Core;
using FluentAssertions;
using Microsoft.Data.SqlClient;
using SPO2SQL.SqlServer;
using Xunit;

namespace SPO2SQL.Core.Tests;

public class SqlConnectionFactoryTests
{
    private const string PasswordConnectionString =
        "Server=sql01;Database=SPO2SQL;User Id=spo2sql;Password=TopSecret123;Encrypt=true;TrustServerCertificate=false;";

    // Built with SqlConnectionStringBuilder rather than a connection-string
    // literal: a literal without Encrypt=true ("Encrypt=false" here) taints
    // the factory parameter in CodeQL's cs/insecure-sql-connection analysis
    // and flags the production sinks, even though the tests below verify the
    // factory rejects this string unless encryption enforcement is opted out.
    private static string UnencryptedConnectionString =>
        new SqlConnectionStringBuilder
        {
            DataSource = "sql01",
            InitialCatalog = "SPO2SQL",
            IntegratedSecurity = true,
            Encrypt = false,
            TrustServerCertificate = true
        }.ConnectionString;

    [Fact]
    public void CreateConnection_WithoutAzureIdentity_KeepsStringAndNoTokenCallback()
    {
        using var connection = SqlConnectionFactory.CreateConnection(PasswordConnectionString, useAzureIdentity: false);

        connection.AccessTokenCallback.Should().BeNull();
        connection.ConnectionString.Should().Contain("TopSecret123");
    }

    [Fact]
    public void CreateConnection_WithAzureIdentity_StripsCredentialsAndSetsTokenCallback()
    {
        // Enforcement off: stripping is the belt-and-braces path for callers
        // who opted out of the policy check.
        using var connection = SqlConnectionFactory.CreateConnection(
            PasswordConnectionString + "Integrated Security=true;", useAzureIdentity: true, enforceEncryption: false);

        connection.AccessTokenCallback.Should().NotBeNull();
        connection.ConnectionString.Should().NotContain("TopSecret123");

        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        builder.UserID.Should().BeEmpty();
        builder.Password.Should().BeEmpty();
        builder.IntegratedSecurity.Should().BeFalse();
    }

    [Fact]
    public void CreateConnection_EnforcementOnByDefault_RejectsUnencryptedString()
    {
        Action act = () => SqlConnectionFactory.CreateConnection(
            UnencryptedConnectionString,
            useAzureIdentity: false);

        act.Should().Throw<InvalidOperationException>().WithMessage("*Encrypt=true*");
    }

    [Fact]
    public void CreateConnection_EnforcementOff_AllowsUnencryptedString()
    {
        using var connection = SqlConnectionFactory.CreateConnection(
            UnencryptedConnectionString,
            useAzureIdentity: false,
            enforceEncryption: false);

        connection.Should().NotBeNull();

        // The opt-out string really is unencrypted/trusting, so the rejection
        // test above exercises the policy rather than passing vacuously.
        var builder = new SqlConnectionStringBuilder(connection.ConnectionString);
        ((bool)builder.Encrypt).Should().BeFalse();
        builder.TrustServerCertificate.Should().BeTrue();
    }

    [Fact]
    public void CreateConnection_AzureIdentityWithPassword_IsRejectedByPolicy()
    {
        Action act = () => SqlConnectionFactory.CreateConnection(PasswordConnectionString, useAzureIdentity: true);

        act.Should().Throw<InvalidOperationException>().WithMessage("*passwordless*");
    }

    private sealed class FakeCredential : TokenCredential
    {
        public string[]? LastScopes { get; private set; }

        public override AccessToken GetToken(
            TokenRequestContext request, CancellationToken cancellationToken)
        {
            LastScopes = request.Scopes.ToArray();
            return new AccessToken("fake-token", DateTimeOffset.UtcNow.AddHours(1));
        }

        public override ValueTask<AccessToken> GetTokenAsync(
            TokenRequestContext request, CancellationToken cancellationToken) =>
            new(GetToken(request, cancellationToken));
    }

    [Fact]
    public async Task AcquireAccessTokenAsync_RequestsAzureSqlScopeAndReturnsToken()
    {
        var credential = new FakeCredential();

        SqlAuthenticationToken token = await SqlConnectionFactory.AcquireAccessTokenAsync(
            credential, CancellationToken.None);

        token.AccessToken.Should().Be("fake-token");
        token.ExpiresOn.Should().BeAfter(DateTimeOffset.UtcNow);
        credential.LastScopes.Should().BeEquivalentTo(["https://database.windows.net/.default"]);
    }

    [Fact]
    public void TruncateIndexName_LongNamesDifferingOnlyAtEnd_StayDistinctAndBounded()
    {
        string prefix = new string('t', 124);
        string first = SqlSyncStore.TruncateIndexName($"IX_{prefix}A_Retention");
        string second = SqlSyncStore.TruncateIndexName($"IX_{prefix}B_Retention");

        first.Length.Should().BeLessThanOrEqualTo(128);
        second.Length.Should().BeLessThanOrEqualTo(128);
        first.Should().NotBe(second);
    }

    [Theory]
    [InlineData("[nvarchar](MAX)", "nvarchar")]
    [InlineData("[nvarchar](100)", "nvarchar")]
    [InlineData("[decimal](18,2)", "decimal")]
    [InlineData("numeric", "decimal")]
    [InlineData("[datetime2]", "datetime2")]
    [InlineData("[datetime]", "datetime")]
    [InlineData("INT", "int")]
    [InlineData("[sql_variant]", "sql_variant")]
    [InlineData("[uniqueidentifier]", "uniqueidentifier")]
    public void NormalizeBaseSqlType_StripsBracketsParamsAndAliases(string sqlType, string expected)
    {
        SqlSyncStore.NormalizeBaseSqlType(sqlType).Should().Be(expected);
    }
}
