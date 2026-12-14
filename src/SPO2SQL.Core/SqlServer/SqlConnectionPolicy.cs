using Microsoft.Data.SqlClient;

namespace SPO2SQL.SqlServer;

/// <summary>
/// SQL connection-string policy: encryption enforcement and the
/// passwordless-Entra rule. Lives in Core so every connection-creating
/// entry point (sync, health check, history recording) enforces it —
/// not just the console host's startup validation.
/// </summary>
internal static class SqlConnectionPolicy
{
    /// <summary>Validates a connection string; returns an error message or null when valid.</summary>
    public static string? Validate(string connectionString, bool enforceEncryption, bool useAzureIdentity)
    {
        SqlConnectionStringBuilder builder;
        try
        {
            builder = new SqlConnectionStringBuilder(connectionString);
        }
        catch (ArgumentException ex)
        {
            return $"SQL connection string is invalid: {ex.Message}";
        }

        return Evaluate(
            builder.Encrypt,
            builder.TrustServerCertificate,
            builder.IntegratedSecurity,
            builder.UserID,
            builder.Password,
            enforceEncryption,
            useAzureIdentity);
    }

    /// <summary>Evaluates the policy over already-read builder values.</summary>
    public static string? Evaluate(
        bool encryptionEnabled,
        bool trustsServerCertificate,
        bool integratedSecurity,
        string? userId,
        string? password,
        bool enforceEncryption,
        bool useAzureIdentity)
    {
        if (enforceEncryption && (!encryptionEnabled || trustsServerCertificate))
        {
            return "SQL encryption enforcement requires Encrypt=true and TrustServerCertificate=false.";
        }

        // NOTE: presence is tested via property values, not ContainsKey
        // (which is true for canonical keys even when unset).
        if (useAzureIdentity &&
            (integratedSecurity ||
             !string.IsNullOrEmpty(userId) ||
             !string.IsNullOrEmpty(password)))
        {
            return "Sql:UseAzureIdentity=true requires a passwordless connection string: remove User ID/Password " +
                   "and Integrated Security (Entra ID tokens are acquired via DefaultAzureCredential).";
        }

        return null;
    }
}
