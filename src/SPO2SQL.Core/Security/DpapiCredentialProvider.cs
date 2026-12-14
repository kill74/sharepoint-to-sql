using System.Runtime.Versioning;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using SPO2SQL.Logging;

namespace SPO2SQL.Security;

/// <summary>
/// Windows DPAPI credential store. All entry points fail fast on other platforms so
/// callers can fall back to environment variables or user secrets.
/// </summary>
public class DpapiCredentialProvider : ICredentialProvider
{
    private sealed record StoredCredentials(string Username, string Password, string SqlConnectionString)
    {
        // Records synthesize a ToString that prints every member; never let
        // stored secrets reach logs or debugger displays through it.
        public override string ToString() =>
            "StoredCredentials { Username = ***, Password = ***, SqlConnectionString = *** }";
    }

    private static string FilePath => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SPO2SQL",
        "credentials.enc");

    public (string Username, string Password, string SqlConnectionString)? GetCredentials()
    {
        if (!OperatingSystem.IsWindows() || !File.Exists(FilePath))
        {
            return null;
        }

        try
        {
            byte[] encrypted = File.ReadAllBytes(FilePath);
            byte[] decrypted = ProtectedData.Unprotect(encrypted, null, DataProtectionScope.CurrentUser);
            string plaintext;
            try
            {
                plaintext = Encoding.UTF8.GetString(decrypted);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(decrypted);
            }

            var credentials = JsonSerializer.Deserialize<StoredCredentials>(plaintext);
            return credentials is { Username.Length: > 0, Password.Length: > 0 }
                ? (credentials.Username, credentials.Password, credentials.SqlConnectionString ?? string.Empty)
                : null;
        }
        catch (Exception ex)
        {
            // Never fail the provider chain on a corrupt store, but make the
            // fallback visible instead of silently using other credentials.
            Logger.LogDebug($"DPAPI credential store could not be read ({ex.Message}); ignoring it.");
            return null;
        }
    }

    [SupportedOSPlatform("windows")]
    public static void SaveCredentials(string username, string password, string connectionString)
    {
        if (!OperatingSystem.IsWindows())
        {
            throw new PlatformNotSupportedException("DPAPI credential storage is only available on Windows.");
        }

        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);
        ArgumentNullException.ThrowIfNull(connectionString);

        string dir = Path.GetDirectoryName(FilePath)
            ?? throw new InvalidOperationException("Could not determine the credential storage directory.");
        Directory.CreateDirectory(dir);

        string plaintext = JsonSerializer.Serialize(
            new StoredCredentials(username, password, connectionString));
        byte[] data = Encoding.UTF8.GetBytes(plaintext);
        byte[] encrypted;
        try
        {
            encrypted = ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(data);
        }

        File.WriteAllBytes(FilePath, encrypted);
        RestrictToCurrentUser(FilePath);
    }

    /// <summary>
    /// DPAPI protects the contents, but the file itself should not be readable by
    /// other local accounts. Explicitly replace inherited ACLs with current-user-only access.
    /// </summary>
    private static void RestrictToCurrentUser(string path)
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        WindowsIdentity? identity = WindowsIdentity.GetCurrent();
        if (identity.User == null)
        {
            throw new InvalidOperationException("Could not determine the current Windows identity.");
        }

        var security = new FileSecurity();
        security.SetAccessRuleProtection(isProtected: true, preserveInheritance: false);
        security.AddAccessRule(new FileSystemAccessRule(
            identity.User,
            FileSystemRights.FullControl,
            AccessControlType.Allow));

        new FileInfo(path).SetAccessControl(security);
    }
}
