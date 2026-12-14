using Azure.Core;
using Azure.Identity;
using Microsoft.Data.SqlClient;

namespace SPO2SQL.SqlServer;

/// <summary>
/// Single place that creates SQL connections for the sync pipeline, so the
/// optional Entra ID (passwordless) authentication path cannot drift between
/// the sync connection, the health-check probe and history recording.
/// </summary>
internal static class SqlConnectionFactory
{
    private static readonly string[] s_databaseScopes = ["https://database.windows.net/.default"];

    private static readonly Lazy<TokenCredential> s_credential =
        new(() => new DefaultAzureCredential());

    /// <summary>Credential factory seam (tests substitute a fake credential).</summary>
    internal static Func<TokenCredential> CredentialFactory { get; set; } = () => s_credential.Value;

    /// <summary>Acquires an Entra access token for Azure SQL with the given credential.</summary>
    internal static async Task<SqlAuthenticationToken> AcquireAccessTokenAsync(
        TokenCredential credential, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(credential);

        TokenRequestContext request = new(s_databaseScopes);
        AccessToken result = await credential
            .GetTokenAsync(request, cancellationToken)
            .ConfigureAwait(false);
        return new SqlAuthenticationToken(result.Token, result.ExpiresOn);
    }

    /// <summary>
    /// Creates an unopened connection; Entra token acquisition is wired before
    /// Open when requested. Encryption policy is enforced here (not only in
    /// the host) unless <paramref name="enforceEncryption"/> is explicitly false.
    /// </summary>
    public static SqlConnection CreateConnection(
        string connectionString, bool useAzureIdentity, bool enforceEncryption = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(connectionString);

        if (enforceEncryption &&
            SqlConnectionPolicy.Validate(connectionString, enforceEncryption: true, useAzureIdentity) is string policyError)
        {
            throw new InvalidOperationException(policyError);
        }

        var connection = new SqlConnection(connectionString);
        if (!useAzureIdentity)
        {
            return connection;
        }

        // Entra tokens replace any SQL-auth credentials in the string
        // (startup validation already rejects those; belt-and-braces here
        // for direct library use).
        var builder = new SqlConnectionStringBuilder(connectionString);
        builder.Remove("User ID");
        builder.Remove("User Id");
        builder.Remove("UID");
        builder.Remove("Password");
        builder.Remove("Pwd");
        builder.Remove("Integrated Security");
        connection.ConnectionString = builder.ConnectionString;

        connection.AccessTokenCallback = (_, token) =>
            AcquireAccessTokenAsync(CredentialFactory(), token);

        return connection;
    }

    /// <summary>Creates and opens a connection.</summary>
    public static async Task<SqlConnection> CreateOpenConnectionAsync(
        string connectionString, bool useAzureIdentity, CancellationToken cancellationToken, bool enforceEncryption = true)
    {
        SqlConnection connection = CreateConnection(connectionString, useAzureIdentity, enforceEncryption);
        try
        {
            await connection.OpenAsync(cancellationToken).ConfigureAwait(false);
            return connection;
        }
        catch
        {
            connection.Dispose();
            throw;
        }
    }
}
