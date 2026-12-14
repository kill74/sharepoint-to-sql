using SPO2SQL.Security;

namespace SPO2SQL;

/// <summary>
/// Implements the --setup-secrets command in the real console host.
/// Secrets are read with masked input (no echo) and are not trimmed:
/// passwords may legitimately contain leading/trailing spaces.
/// </summary>
internal static class CredentialSetup
{
    public static int Run()
    {
        // Interactive prompts need a real console (ReadKey throws otherwise).
        if (Console.IsInputRedirected)
        {
            Console.Error.WriteLine("ERROR: --setup-secrets requires an interactive terminal (stdin is redirected).");
            return SyncExitCode.ConfigurationFailure;
        }

        // Check the platform before prompting for anything secret.
        if (!OperatingSystem.IsWindows())
        {
            Console.Error.WriteLine("ERROR: DPAPI encryption is not available on this platform.");
            Console.Error.WriteLine("Use environment variables or user secrets instead.");
            return SyncExitCode.ConfigurationFailure;
        }

        Console.WriteLine("=== Secure Credential Setup ===");
        Console.WriteLine("Credentials will be encrypted and stored in the current user's profile.");
        Console.WriteLine();

        string? username = Read("SharePoint Username: ");
        string? password = ReadSecret("SharePoint Password: ");
        string? connectionString = ReadSecret("SQL Connection String: ");

        if (string.IsNullOrEmpty(username) || string.IsNullOrEmpty(password))
        {
            Console.Error.WriteLine("ERROR: Username and password are required.");
            return SyncExitCode.ConfigurationFailure;
        }

        try
        {
            DpapiCredentialProvider.SaveCredentials(username, password, connectionString ?? string.Empty);
            Console.WriteLine("Credentials saved securely.");
            return SyncExitCode.Success;
        }
        catch (PlatformNotSupportedException)
        {
            Console.Error.WriteLine("ERROR: DPAPI encryption is not available on this platform.");
            Console.Error.WriteLine("Use environment variables or user secrets instead.");
            return SyncExitCode.ConfigurationFailure;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ERROR: Failed to save credentials: {ex.Message}");
            return SyncExitCode.GenericFailure;
        }
    }

    private static string? Read(string prompt)
    {
        Console.Write(prompt);
        return Console.ReadLine()?.Trim();
    }

    /// <summary>Reads a line with masked echo. The value is returned exactly as typed.</summary>
    private static string? ReadSecret(string prompt)
    {
        Console.Write(prompt);

        var buffer = new System.Text.StringBuilder();
        while (true)
        {
            ConsoleKeyInfo key = Console.ReadKey(intercept: true);
            if (key.Key == ConsoleKey.Enter)
            {
                Console.WriteLine();
                break;
            }

            if (key.Key == ConsoleKey.Backspace)
            {
                if (buffer.Length > 0)
                {
                    buffer.Length--;
                    Console.Write("\b \b");
                }

                continue;
            }

            if (!char.IsControl(key.KeyChar))
            {
                buffer.Append(key.KeyChar);
                Console.Write('*');
            }
        }

        return buffer.ToString();
    }
}
