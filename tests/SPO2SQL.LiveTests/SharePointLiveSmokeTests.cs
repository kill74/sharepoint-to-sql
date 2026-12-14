using Microsoft.SharePoint.Client;
using SPO2SQL.Configuration;
using SPO2SQL.SharePoint;
using SPO2SQL.XmlConfig;
using Xunit;

namespace SPO2SQL.LiveTests;

/// <summary>
/// Opt-in live-tenant smoke tests: the SharePoint counterpart of the SQL
/// integration suite. They prove app-only authentication, CSOM context
/// building, list metadata loading and paged reads against a real tenant.
///
/// Required environment (never commit real values):
///   SPO2SQL_LIVE_SP_SITE_URL        e.g. https://your-tenant.sharepoint.com/sites/smoke
///   SPO2SQL_LIVE_SP_TENANT_ID       app registration tenant GUID
///   SPO2SQL_LIVE_SP_CLIENT_ID       app registration client GUID
///   SPO2SQL_LIVE_SP_CERT_PATH       absolute path to the app .pfx
///   SPO2SQL_LIVE_SP_CERT_PASSWORD   optional PFX password
///   SPO2SQL_LIVE_SP_LIST_NAME       display title of a list the app can read
///   SPO2SQL_LIVE_SP_LIST_PATH       site-relative path, e.g. Lists/Smoke
///
/// Without them the tests fail loudly (same policy as the SQL fixture):
/// a missing variable must never turn this suite into a green no-op.
/// Run explicitly:  dotnet test tests/SPO2SQL.LiveTests
/// CI runs it weekly only when the corresponding secrets are configured
/// (see .github/workflows/live-sharepoint.yml).
/// </summary>
[Trait("Category", "LiveSharePoint")]
public class SharePointLiveSmokeTests
{
    private static string? Env(string name) =>
        string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name))
            ? null
            : Environment.GetEnvironmentVariable(name);

    private static SyncSettings RequireSettings()
    {
        string? siteUrl = Env("SPO2SQL_LIVE_SP_SITE_URL");
        string? tenantId = Env("SPO2SQL_LIVE_SP_TENANT_ID");
        string? clientId = Env("SPO2SQL_LIVE_SP_CLIENT_ID");
        string? certPath = Env("SPO2SQL_LIVE_SP_CERT_PATH");
        string? listName = Env("SPO2SQL_LIVE_SP_LIST_NAME");
        string? listPath = Env("SPO2SQL_LIVE_SP_LIST_PATH");

        Assert.True(
            siteUrl != null && tenantId != null && clientId != null &&
            certPath != null && listName != null && listPath != null,
            "Live SharePoint tests require SPO2SQL_LIVE_SP_* environment variables " +
            "(SITE_URL, TENANT_ID, CLIENT_ID, CERT_PATH, LIST_NAME, LIST_PATH). " +
            "Refusing to pass without running against a tenant.");

        return new SyncSettings
        {
            SiteUrl = siteUrl!,
            SqlConnectionString = "Server=(localdb)\\MSSQLLocalDB;Initial Catalog=unused;", // factory never touches SQL
            TenantId = tenantId,
            ClientId = clientId,
            CertificatePath = certPath,
            CertificatePassword = Env("SPO2SQL_LIVE_SP_CERT_PASSWORD")
        };
    }

    [Fact]
    public async Task AppOnlyAuth_AcquiresTokenForSite()
    {
        SyncSettings settings = RequireSettings();
        using var user = SPOUserFactory.Create(settings);

        string token = await user.GetAccessTokenAsync(settings.SiteUrl);

        Assert.False(string.IsNullOrWhiteSpace(token));
        Assert.Equal(3, token.Split('.').Length); // JWT header.payload.signature
    }

    [Fact]
    public async Task ListMetadata_AndFirstPageRead_Succeed()
    {
        SyncSettings settings = RequireSettings();
        string listName = Env("SPO2SQL_LIVE_SP_LIST_NAME")!;
        string listPath = Env("SPO2SQL_LIVE_SP_LIST_PATH")!;

        ConfigurationReader.SetSharePointBaseUrl(settings.SiteUrl);
        using var user = SPOUserFactory.Create(settings);
        using var list = new SPOList
        {
            Site = listPath,
            SPOUser = user,
            Name = listName,
            PageSize = 10,
            TimeoutSeconds = 120,
            MaxRetries = 3,
            InitialRetryDelayMs = 1000
        };

        await list.LoadListMetadataAsync();

        Assert.NotEmpty(list.Fields);

        bool sawPage = false;
        await foreach (List<ListItem> page in list.ReadPagesAsync())
        {
            sawPage = true;
            Assert.True(page.Count <= 10);
            break; // first page only: this is a smoke test, not a sync
        }

        Assert.True(sawPage, "ReadPagesAsync yielded no page at all.");
    }
}
