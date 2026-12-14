using SPO2SQL.Configuration;

namespace SPO2SQL.SharePoint;

/// <summary>
/// Parameters for app-only (client credentials) authentication.
/// </summary>
public sealed record AppOnlyAuthSettings(
    string TenantId,
    string ClientId,
    string CertificatePath,
    string? CertificatePassword);

/// <summary>
/// Creates the authentication context used by every SharePoint operation.
/// </summary>
public static class SPOUserFactory
{
    public static SPOUser Create(SyncSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);

        // Legacy ROPC requires explicit opt-in at every entry point, not
        // just in the console host's startup validation.
        if (!settings.HasAppOnlyAuth && !settings.AllowLegacyAuthentication)
        {
            throw new InvalidOperationException(
                "Legacy username/password authentication is disabled. Configure app-only " +
                "authentication (TenantId, ClientId, CertificatePath) or set " +
                "AllowLegacyAuthentication=true to opt in explicitly.");
        }

        return settings.HasAppOnlyAuth
            ? new SPOUser(new AppOnlyAuthSettings(
                settings.TenantId!,
                settings.ClientId!,
                settings.CertificatePath!,
                settings.CertificatePassword))
            : new SPOUser(settings.Username, settings.Password);
    }
}
