using System.Collections.Concurrent;
using Microsoft.SharePoint.Client;
using SPO2SQL.Logging;
using SPO2SQL.XmlConfig;

namespace SPO2SQL.SharePoint;

public class Context : IDisposable
{
    /// <summary>
    /// Caches the lightweight site metadata (title/URL) per full site URL. Each list
    /// still gets its own <see cref="ClientContext"/> (CSOM contexts are not safe to
    /// share across concurrent queries), but only the first list pointing at a site
    /// pays the extra web-metadata round trip.
    /// </summary>
    private static readonly ConcurrentDictionary<string, (string Title, string Url)> s_siteMetadata = new(StringComparer.OrdinalIgnoreCase);

    // Per-site gates so parallel lists for the same site load its metadata once
    // instead of all missing the cache simultaneously.
    private static readonly ConcurrentDictionary<string, SemaphoreSlim> s_siteMetadataLocks = new(StringComparer.OrdinalIgnoreCase);

    internal Web? web;

    public string Site { get; set; } = string.Empty;

    public SPOUser SPOUser { get; set; } = null!;

    public ClientContext Ctx { get; set; } = null!;

    /// <summary>CSOM request timeout in seconds. Values &lt;= 0 leave the CSOM default untouched.</summary>
    public int TimeoutSeconds { get; set; } = 120;

    public async Task BuildContextAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            string baseUrl = ConfigurationReader.GetSharePointBaseUrl()
                ?? throw new InvalidOperationException(
                    "SharePoint base URL is not configured. Set SharePoint:SiteUrl " +
                    "(or Configuration/SharePoint/BaseUrl in the XML config) before building a context.");

            string url = $"{baseUrl.TrimEnd('/')}/{Site?.TrimStart('/') ?? throw new InvalidOperationException("Site is not set. Set the Site property before building context.")}";
            Logger.LogDebug($"Building SharePoint context for: {url}");

            // Validate before allocating the context so a failure cannot leak it.
            ArgumentNullException.ThrowIfNull(SPOUser);

            var clientContext = new ClientContext(url);
            // Track immediately: any failure below (e.g. auth registration)
            // must not leak the undisposed context.
            ClientContext? previousContext = Ctx;
            Ctx = clientContext;
            previousContext?.Dispose();

            if (TimeoutSeconds > 0)
            {
                clientContext.RequestTimeout = TimeoutSeconds * 1000;
            }

            SPOUser.ApplyAuthentication(clientContext, url);

            Web currentWeb = Ctx.Web;
            web = currentWeb;

            if (s_siteMetadata.TryGetValue(url, out var cached))
            {
                Logger.LogDebug($"SharePoint context established for cached site: {cached.Title}");
            }
            else
            {
                SemaphoreSlim siteLock = s_siteMetadataLocks.GetOrAdd(url, static _ => new SemaphoreSlim(1, 1));
                await siteLock.WaitAsync(cancellationToken).ConfigureAwait(false);
                try
                {
                    if (s_siteMetadata.TryGetValue(url, out cached))
                    {
                        Logger.LogDebug($"SharePoint context established for cached site: {cached.Title}");
                    }
                    else
                    {
                        Ctx.Load(currentWeb, w => w.Title, w => w.Url);
                        await ExecuteQueryAsync(cancellationToken).ConfigureAwait(false);
                        s_siteMetadata.TryAdd(url, (currentWeb.Title, currentWeb.Url));
                        Logger.LogDebug($"SharePoint context established successfully for site: {currentWeb.Title}");
                    }
                }
                finally
                {
                    siteLock.Release();
                }
            }
        }
        catch (Exception ex)
        {
            Logger.LogError($"Failed to build SharePoint context for site '{Site}'", ex);
            throw;
        }
    }

    protected async Task ExecuteQueryAsync(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        await Ctx.ExecuteQueryWithCancellationAsync(cancellationToken).ConfigureAwait(false);
    }

    public void Dispose()
    {
        Ctx?.Dispose();
        web = null;
        GC.SuppressFinalize(this);
    }


}
