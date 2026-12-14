using System.Reflection;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using FluentAssertions;
using SPO2SQL.Configuration;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class ApplicationOptionsTests
{
    [Fact]
    public void Validate_WithUndefinedLogLevel_ReturnsError()
    {
        var options = new ApplicationOptions { LogLevel = (Microsoft.Extensions.Logging.LogLevel)999 };

        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options,
            new System.ComponentModel.DataAnnotations.ValidationContext(options),
            results,
            validateAllProperties: true);

        results.Should().Contain(result =>
            result.ErrorMessage != null && result.ErrorMessage.Contains("LogLevel"));
    }

    [Fact]
    public void ApplicationOptions_DefaultValues_AreSet()
    {
        var options = new ApplicationOptions();

        options.Name.Should().Be("SharePoint Sync Tool");
        // The option default is a fallback only; it must track the assembly
        // version (single source: Directory.Build.props / release stamp).
        string assemblyVersion = typeof(ApplicationOptions).Assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()!
            .InformationalVersion.Split('+')[0];
        options.Version.Should().Be(assemblyVersion);
        options.Environment.Should().Be("Production");
        options.EnableMetrics.Should().BeTrue();
        options.EnableHealthChecks.Should().BeTrue();
        options.MaxParallelLists.Should().Be(8);
        options.ValidateOnly.Should().BeFalse();
        options.EnableConsoleTelemetry.Should().BeFalse();
        options.EnableTracing.Should().BeTrue();
        options.JsonConsoleLogging.Should().BeFalse();
        options.ShutdownTimeoutSeconds.Should().Be(300);
        options.AllowLegacyAuthentication.Should().BeFalse();
        options.AlertWebhookUrl.Should().BeNull();
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("", true)]
    [InlineData("   ", true)]
    [InlineData("https://hooks.example.test/abc", true)]
    [InlineData("http://localhost:9000/hook", true)]
    [InlineData("http://127.0.0.1:9000/hook", true)]
    [InlineData("http://hooks.example.test/hook", false)]
    [InlineData("not-a-url", false)]
    [InlineData("ftp://example.test/x", false)]
    public void Validate_AlertWebhookUrl_AcceptsEmptyOrHttpUrl(string? url, bool valid)
    {
        var options = new ApplicationOptions { AlertWebhookUrl = url };

        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options,
            new System.ComponentModel.DataAnnotations.ValidationContext(options),
            results,
            validateAllProperties: true);

        results.Count(r => r.MemberNames.Contains(nameof(ApplicationOptions.AlertWebhookUrl)))
            .Should().Be(valid ? 0 : 1);
    }
}

public class SharePointOptionsTests
{
    [Fact]
    public void SharePointOptions_DefaultValues_AreSet()
    {
        var options = new SharePointOptions();

        options.TimeoutSeconds.Should().Be(120);
        options.MaxRetries.Should().Be(3);
        options.InitialRetryDelayMs.Should().Be(1000);
        options.Username.Should().BeEmpty();
        options.Password.Should().BeEmpty();
        options.SiteUrl.Should().BeEmpty();
    }

    [Fact]
    public void Validate_WithUsernameAndPassword_UsesLegacyAuthentication()
    {
        var options = new SharePointOptions
        {
            SiteUrl = "https://contoso.sharepoint.com",
            Username = "user@contoso.com",
            Password = "secret"
        };

        Validate(options).Should().BeEmpty();
        options.HasAppOnlyAuth.Should().BeFalse();
    }

    [Fact]
    public void Validate_WithUserInfoInSiteUrl_ReturnsError()
    {
        var options = new SharePointOptions
        {
            SiteUrl = "https://user:TOPSECRET@contoso.sharepoint.com",
            Username = "user@contoso.com",
            Password = "secret"
        };

        Validate(options).Should().Contain(result =>
            result.ErrorMessage != null &&
            result.ErrorMessage.Contains("must not contain credentials"));
    }

    [Fact]
    public void ToString_RedactsSecrets()
    {
        var sharePoint = new SharePointOptions
        {
            SiteUrl = "https://contoso.sharepoint.com",
            Username = "user@contoso.com",
            Password = "TOPSECRET1",
            CertificatePassword = "TOPSECRET2"
        };
        sharePoint.ToString().Should().NotContain("TOPSECRET");

        var sql = new SqlOptions { ConnectionString = "Server=x;Password=TOPSECRET3;" };
        sql.ToString().Should().NotContain("TOPSECRET");
    }

    [Fact]
    public void Validate_WithHttpSiteUrl_ReturnsError()
    {
        var options = new SharePointOptions
        {
            SiteUrl = "http://contoso.sharepoint.com",
            Username = "user@contoso.com",
            Password = "secret"
        };

        Validate(options).Should().Contain(result =>
            result.ErrorMessage == "SharePoint site URL must use HTTPS.");
    }

    [Fact]
    public void Validate_WithoutAnyAuthenticationMode_ReturnsError()
    {
        var options = new SharePointOptions
        {
            SiteUrl = "https://contoso.sharepoint.com"
        };

        Validate(options).Should().NotBeEmpty();
    }

    [Fact]
    public void Validate_WithCompleteAppOnlySettings_AcceptsExistingCertificate()
    {
        (string certificatePath, string certificatePassword) =
            CreateTestCertificate(DateTimeOffset.UtcNow.AddYears(1));
        try
        {
            var options = new SharePointOptions
            {
                SiteUrl = "https://contoso.sharepoint.com",
                TenantId = Guid.NewGuid().ToString(),
                ClientId = Guid.NewGuid().ToString(),
                CertificatePath = certificatePath,
                CertificatePassword = certificatePassword
            };

            Validate(options).Should().BeEmpty();
            options.HasAppOnlyAuth.Should().BeTrue();
        }
        finally
        {
            File.Delete(certificatePath);
        }
    }

    [Fact]
    public void Validate_WithExpiredCertificate_ReturnsError()
    {
        (string certificatePath, string certificatePassword) =
            CreateTestCertificate(DateTimeOffset.UtcNow.AddDays(-1));
        try
        {
            var options = new SharePointOptions
            {
                SiteUrl = "https://contoso.sharepoint.com",
                TenantId = Guid.NewGuid().ToString(),
                ClientId = Guid.NewGuid().ToString(),
                CertificatePath = certificatePath,
                CertificatePassword = certificatePassword
            };

            Validate(options).Should().Contain(result =>
                result.ErrorMessage != null && result.ErrorMessage.Contains("expired", StringComparison.Ordinal));
        }
        finally
        {
            File.Delete(certificatePath);
        }
    }

    [Fact]
    public void Validate_WithNonGuidTenantOrClient_ReturnsError()
    {
        (string certificatePath, string certificatePassword) =
            CreateTestCertificate(DateTimeOffset.UtcNow.AddYears(1));
        try
        {
            var options = new SharePointOptions
            {
                SiteUrl = "https://contoso.sharepoint.com",
                TenantId = "not-a-guid",
                ClientId = "also-not-a-guid",
                CertificatePath = certificatePath,
                CertificatePassword = certificatePassword
            };

            Validate(options).Should().Contain(result =>
                result.ErrorMessage == "SharePoint TenantId must be a GUID.");
            Validate(options).Should().Contain(result =>
                result.ErrorMessage == "SharePoint ClientId must be a GUID.");
        }
        finally
        {
            File.Delete(certificatePath);
        }
    }

    private static (string Path, string Password) CreateTestCertificate(DateTimeOffset notAfter)
    {
        const string password = "test-password";
        using var rsa = RSA.Create(2048);
        var request = new CertificateRequest(
            "CN=SPO2SQL.Test", rsa, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        using var certificate = request.CreateSelfSigned(
            DateTimeOffset.UtcNow.AddDays(-2), notAfter);

        string path = Path.GetTempFileName();
        File.WriteAllBytes(path, certificate.Export(X509ContentType.Pkcs12, password));
        return (path, password);
    }

    [Fact]
    public void Validate_WithMissingCertificate_ReturnsError()
    {
        var options = new SharePointOptions
        {
            SiteUrl = "https://contoso.sharepoint.com",
            TenantId = "tenant-id",
            ClientId = "client-id",
            CertificatePath = Path.Combine(Path.GetTempPath(), Guid.NewGuid() + ".pfx")
        };

        Validate(options).Should().NotBeEmpty();
    }

    private static List<System.ComponentModel.DataAnnotations.ValidationResult> Validate(SharePointOptions options)
    {
        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options,
            new System.ComponentModel.DataAnnotations.ValidationContext(options),
            results,
            validateAllProperties: true);
        return results;
    }
}

public class SqlOptionsTests
{
    [Fact]
    public void SqlOptions_DefaultValues_AreSet()
    {
        var options = new SqlOptions();

        options.CommandTimeoutSeconds.Should().Be(300);
        options.BatchSize.Should().Be(500);
        options.SharePointPageSize.Should().BeNull();
        options.SqlBulkCopyBatchSize.Should().BeNull();
        options.EnforceEncryption.Should().BeTrue();
        options.ConnectionString.Should().BeEmpty();
    }
}
