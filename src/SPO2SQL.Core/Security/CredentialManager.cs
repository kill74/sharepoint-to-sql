using System;
using System.Collections.Generic;
using SPO2SQL.Logging;

namespace SPO2SQL.Security;

public static class CredentialManager
{
    private static readonly List<ICredentialProvider> Providers = [];
    private static readonly object _lock = new();
    private static bool _initialized;

    private static void EnsureInitialized()
    {
        if (_initialized)
        {
            return;
        }

        lock (_lock)
        {
            if (_initialized)
            {
                return;
            }

            _initialized = true;
            Providers.Add(new EnvCredentialProvider());
            Providers.Add(new DpapiCredentialProvider());
        }
    }

    public static void RegisterFallbackProvider(ICredentialProvider provider)
    {
        EnsureInitialized();
        ArgumentNullException.ThrowIfNull(provider);

        lock (_lock)
        {
            Providers.Add(provider);
        }
    }

    public static string GetSqlConnectionString()
    {
        EnsureInitialized();

        foreach (var provider in GetProvidersSnapshot())
        {
            var result = provider.GetCredentials();
            if (result != null && !string.IsNullOrEmpty(result.Value.SqlConnectionString))
            {
                Logger.Log(2, $"[CredentialManager] Using provider: {provider.GetType().Name}");
                return result.Value.SqlConnectionString;
            }
        }

        throw new InvalidOperationException("No credential provider returned a valid SQL connection string.");
    }

    private static ICredentialProvider[] GetProvidersSnapshot()
    {
        lock (_lock)
        {
            return Providers.ToArray();
        }
    }
}
