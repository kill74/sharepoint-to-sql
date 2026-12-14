using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using Microsoft.Identity.Client;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;

namespace SPO2SQL.SharePoint;

public sealed class SPOUser : IDisposable
{
    private const string WellKnownClientId = "9bc3ab49-b65d-410a-85ad-de819febfddc";

    private readonly string _plainPassword;
    private readonly IPublicClientApplication? _publicApp;
    private readonly IConfidentialClientApplication? _confidentialApp;
    private readonly X509Certificate2? _certificate;

    // One cached token per OAuth scope, acquired under a per-scope lock so
    // parallel lists on different sites never block each other's first token
    // acquisition. The previous single-slot cache thrashed (a token POST per
    // request) when parallel lists spanned multiple sites.
    private readonly ConcurrentDictionary<string, AuthenticationResult> _tokens = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, SemaphoreSlim> _tokenLocks = new(StringComparer.OrdinalIgnoreCase);

    // Bounded wait for a per-scope token lock: CSOM invokes token acquisition
    // synchronously with no cancellation token, so an unbounded wait could
    // block a thread past host shutdown.
    private static readonly TimeSpan s_tokenLockTimeout = TimeSpan.FromSeconds(120);

    // In-flight slow-path acquisitions; Dispose defers resource teardown
    // until the last one finishes (certificate/semaphores stay usable).
    private int _tokenAcquisitionsInFlight;
    private int _disposed;

    public string Username { get; }

    /// <summary>
    /// Legacy username/password (ROPC) authentication. Kept for environments that
    /// cannot yet use an app-only service principal.
    /// </summary>
    public SPOUser(string username, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(username);
        ArgumentNullException.ThrowIfNull(password);

        Username = username;
        _plainPassword = password;

        _publicApp = PublicClientApplicationBuilder.Create(WellKnownClientId)
            .WithAuthority("https://login.microsoftonline.com/organizations")
            .Build();
    }

    /// <summary>
    /// App-only authentication with a certificate. This is the recommended mode for
    /// unattended jobs because it is not blocked by MFA or Conditional Access.
    /// </summary>
    public SPOUser(AppOnlyAuthSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.TenantId);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.ClientId);
        ArgumentException.ThrowIfNullOrWhiteSpace(settings.CertificatePath);

        _plainPassword = string.Empty;
        Username = $"app:{settings.ClientId}";

        _certificate = X509CertificateLoader.LoadPkcs12FromFile(
            settings.CertificatePath,
            string.IsNullOrWhiteSpace(settings.CertificatePassword) ? null : settings.CertificatePassword);

        _confidentialApp = ConfidentialClientApplicationBuilder.Create(settings.ClientId)
            .WithAuthority($"https://login.microsoftonline.com/{settings.TenantId}")
            .WithCertificate(_certificate)
            .Build();

        Logger.LogInformation($"Using app-only authentication for client {settings.ClientId}");
    }

    /// <summary>SharePoint scope for a site URL: <c>{scheme}://{host}/.default</c>.</summary>
    internal static string GetSharePointScope(string siteUrl)
    {
        var uri = new Uri(siteUrl);
        return $"{uri.Scheme}://{uri.Host}/.default";
    }

    public async Task<string> GetAccessTokenAsync(string siteUrl)
    {
        ObjectDisposedException.ThrowIf(_disposed != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);

        // Tokens are cached per scope, so different site paths on the same
        // host share one SharePoint token.
        string scope = GetSharePointScope(siteUrl);

        // Lock-free fast path: cache hits are the norm after the first request
        // per scope, and CSOM invokes this synchronously on every web request.
        if (_tokens.TryGetValue(scope, out AuthenticationResult? cached) &&
            cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
        {
            return cached.AccessToken;
        }

        // Increment BEFORE touching the lock dictionary: a concurrent
        // Dispose must observe this acquisition as in-flight (deferring
        // resource teardown) even if this thread pauses right here.
        Interlocked.Increment(ref _tokenAcquisitionsInFlight);
        try
        {
            SemaphoreSlim scopeLock = _tokenLocks.GetOrAdd(scope, static _ => new SemaphoreSlim(1, 1));
            bool acquired = await scopeLock.WaitAsync(s_tokenLockTimeout).ConfigureAwait(false);
            if (!acquired)
            {
                throw new TimeoutException(
                    $"Timed out acquiring an access token for scope '{scope}' after {s_tokenLockTimeout.TotalSeconds:0}s.");
            }

            try
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);

                if (_tokens.TryGetValue(scope, out cached) &&
                    cached.ExpiresOn > DateTimeOffset.UtcNow.AddMinutes(5))
                {
                    return cached.AccessToken;
                }

                AuthenticationResult result;
                if (_confidentialApp != null)
                {
                    result = await _confidentialApp
                        .AcquireTokenForClient([scope])
                        .ExecuteAsync()
                        .WaitAsync(s_tokenLockTimeout)
                        .ConfigureAwait(false);
                }
                else
                {
                    try
                    {
#pragma warning disable CS0618 // ROPC is kept only as a fallback for legacy tenants.
                        result = await _publicApp!
                            .AcquireTokenByUsernamePassword([scope], Username, _plainPassword)
                            .ExecuteAsync()
                            .WaitAsync(s_tokenLockTimeout)
                            .ConfigureAwait(false);
#pragma warning restore CS0618
                    }
                    catch (MsalUiRequiredException ex)
                    {
                        Logger.LogError("Interactive login required. MFA or Conditional Access is blocking ROPC.", ex);
                        throw new InvalidOperationException(
                            "SharePoint Online authentication failed: MFA or Conditional Access policy requires interactive login. " +
                            "Configure app-only authentication (TenantId, ClientId and CertificatePath).", ex);
                    }
                }

                _tokens[scope] = result;
                Logger.LogDebug("OAuth token acquired successfully for " + scope);
                return result.AccessToken;
            }
            finally
            {
                scopeLock.Release();
            }
        }
        finally
        {
            if (Interlocked.Decrement(ref _tokenAcquisitionsInFlight) == 0 &&
                Volatile.Read(ref _disposed) != 0)
            {
                DisposeResources();
            }
        }
    }

    public void ApplyAuthentication(ClientContext ctx, string siteUrl)
    {
        ArgumentNullException.ThrowIfNull(ctx);
        ArgumentException.ThrowIfNullOrWhiteSpace(siteUrl);

        ctx.ExecutingWebRequest += (_, e) =>
        {
            string token = GetAccessTokenAsync(siteUrl).GetAwaiter().GetResult();
            e.WebRequestExecutor.RequestHeaders["Authorization"] = "Bearer " + token;
        };
    }

    public void Dispose()
    {
        // Flag first (atomic): concurrent token acquisitions must observe
        // disposal before the semaphore/certificate are torn down.
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        if (Volatile.Read(ref _tokenAcquisitionsInFlight) == 0)
        {
            DisposeResources();
        }
        GC.SuppressFinalize(this);
    }

    private void DisposeResources()
    {
        _certificate?.Dispose();
        foreach (SemaphoreSlim scopeLock in _tokenLocks.Values)
        {
            scopeLock.Dispose();
        }
    }
}
