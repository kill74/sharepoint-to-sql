using System.ComponentModel.DataAnnotations;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace SPO2SQL.Configuration;

public record SharePointOptions : IValidatableObject
{
    public const string SectionName = "SharePoint";

    public string Username { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

    [Required(ErrorMessage = "SharePoint site URL is required")]
    [Url(ErrorMessage = "SharePoint site URL must be a valid URL")]
    public string SiteUrl { get; init; } = string.Empty;

    [Range(10, 600, ErrorMessage = "Timeout must be between 10 and 600 seconds")]
    public int TimeoutSeconds { get; init; } = 120;

    [Range(1, 10, ErrorMessage = "Max retries must be between 1 and 10")]
    public int MaxRetries { get; init; } = 3;

    [Range(100, 10000, ErrorMessage = "Initial retry delay must be between 100 and 10000 ms")]
    public int InitialRetryDelayMs { get; init; } = 1000;

    // App-only authentication. When configured, these take precedence over
    // username/password and work with MFA and Conditional Access policies.
    public string? TenantId { get; init; }

    public string? ClientId { get; init; }

    public string? CertificatePath { get; init; }

    public string? CertificatePassword { get; init; }

    public bool HasAppOnlyAuth =>
        !string.IsNullOrWhiteSpace(TenantId) &&
        !string.IsNullOrWhiteSpace(ClientId) &&
        !string.IsNullOrWhiteSpace(CertificatePath);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        bool hasUserPassword =
            !string.IsNullOrWhiteSpace(Username) &&
            !string.IsNullOrWhiteSpace(Password);

        if (Uri.TryCreate(SiteUrl, UriKind.Absolute, out var siteUri) &&
            siteUri.Scheme != Uri.UriSchemeHttps)
        {
            yield return new ValidationResult(
                "SharePoint site URL must use HTTPS.",
                [nameof(SiteUrl)]);
        }

        if (Uri.TryCreate(SiteUrl, UriKind.Absolute, out var siteUriWithExtras) &&
            (!string.IsNullOrEmpty(siteUriWithExtras.UserInfo) ||
             !string.IsNullOrEmpty(siteUriWithExtras.Query) ||
             !string.IsNullOrEmpty(siteUriWithExtras.Fragment)))
        {
            yield return new ValidationResult(
                "SharePoint site URL must not contain credentials, query, or fragment " +
                "components; use Username/Password or app-only authentication instead.",
                [nameof(SiteUrl)]);
        }

        if (!string.IsNullOrWhiteSpace(Username) &&
            !new EmailAddressAttribute().IsValid(Username))
        {
            yield return new ValidationResult(
                "SharePoint username must be a valid email address.",
                [nameof(Username)]);
        }

        if (!hasUserPassword && !HasAppOnlyAuth)
        {
            yield return new ValidationResult(
                "Configure either Username/Password or app-only authentication " +
                "(TenantId, ClientId and CertificatePath).",
                [nameof(Username), nameof(TenantId), nameof(ClientId), nameof(CertificatePath)]);
        }

        if (HasAppOnlyAuth)
        {
            if (!Guid.TryParse(TenantId, out _))
            {
                yield return new ValidationResult(
                    "SharePoint TenantId must be a GUID.",
                    [nameof(TenantId)]);
            }

            if (!Guid.TryParse(ClientId, out _))
            {
                yield return new ValidationResult(
                    "SharePoint ClientId must be a GUID.",
                    [nameof(ClientId)]);
            }

            if (!File.Exists(ResolvePath(CertificatePath)))
            {
                yield return new ValidationResult(
                    $"The configured SharePoint certificate was not found: '{CertificatePath}'.",
                    [nameof(CertificatePath)]);
            }
            else if (ValidateCertificate(ResolvePath(CertificatePath), CertificatePassword) is ValidationResult certificateResult)
            {
                yield return certificateResult;
            }
        }
    }

    /// <summary>Resolves a possibly-relative configured path against the application directory.</summary>
    internal static string ResolvePath(string? path) =>
        string.IsNullOrEmpty(path)
            ? string.Empty
            : Path.IsPathRooted(path) ? path : Path.Combine(AppContext.BaseDirectory, path);

    // Records synthesize a ToString printing every member; never let secrets
    // reach logs/debug displays through it.
    public override string ToString() =>
        $"SharePointOptions {{ SiteUrl = {SiteUrl}, Username = ***, Password = ***, " +
        $"TenantId = {TenantId}, ClientId = {ClientId}, CertificatePath = {CertificatePath}, CertificatePassword = *** }}";

    private static ValidationResult? ValidateCertificate(string certificatePath, string? certificatePassword)
    {
        X509Certificate2 certificate;
        try
        {
            certificate = X509CertificateLoader.LoadPkcs12FromFile(
                certificatePath,
                string.IsNullOrWhiteSpace(certificatePassword) ? null : certificatePassword);
        }
        catch (Exception ex) when (ex is CryptographicException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            return new ValidationResult(
                $"The configured SharePoint certificate could not be loaded: {ex.Message}",
                [nameof(CertificatePath)]);
        }

        using (certificate)
        {
            DateTime nowUtc = DateTime.UtcNow;
            if (certificate.NotAfter.ToUniversalTime() < nowUtc)
            {
                return new ValidationResult(
                    $"The configured SharePoint certificate expired on {certificate.NotAfter:yyyy-MM-dd}.",
                    [nameof(CertificatePath)]);
            }

            if (certificate.NotBefore.ToUniversalTime() > nowUtc)
            {
                return new ValidationResult(
                    $"The configured SharePoint certificate is not valid until {certificate.NotBefore:yyyy-MM-dd}.",
                    [nameof(CertificatePath)]);
            }

            if (!certificate.HasPrivateKey)
            {
                return new ValidationResult(
                    "The configured SharePoint certificate has no private key; app-only authentication requires the PFX private key.",
                    [nameof(CertificatePath)]);
            }
        }

        return null;
    }
}
