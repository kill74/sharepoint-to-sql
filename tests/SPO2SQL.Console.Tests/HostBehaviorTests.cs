using FluentAssertions;
using SPO2SQL.Configuration;
using SPO2SQL.XmlConfig;
using Xunit;

namespace SPO2SQL.Console.Tests;

public class ProgramSwitchTests
{
    [Theory]
    [InlineData(new[] { "--list" }, new[] { "--Application:ListFilter=" })]
    [InlineData(new[] { "--list=" }, new[] { "--Application:ListFilter=" })]
    [InlineData(new[] { "--list", "Invoices" }, new[] { "--Application:ListFilter=Invoices" })]
    [InlineData(new[] { "--list=Invoices" }, new[] { "--Application:ListFilter=Invoices" })]
    [InlineData(new[] { "--validate-only" }, new[] { "--Application:ValidateOnly=true" })]
    [InlineData(new[] { "--Application:DailyMode=false" }, new[] { "--Application:DailyMode=false" })]
    public void NormalizeArgs_MapsSwitches(string[] args, string[] expected)
    {
        Program.NormalizeArgs(args).Should().Equal(expected);
    }

    [Fact]
    public void NormalizeArgs_ListFollowedByAnotherFlag_EmitsEmptyFilterAndValidateOnly()
    {
        Program.NormalizeArgs(["--list", "--validate-only"])
            .Should().Equal("--Application:ListFilter=", "--Application:ValidateOnly=true");
    }

    [Theory]
    [InlineData(new[] { "--Application:ValidateOnly=true" }, true)]
    [InlineData(new[] { "--Sql:BatchSize", "500" }, true)] // space-separated value form
    [InlineData(new[] { "--contentroot=/srv/spo2sql" }, true)]
    [InlineData(new[] { "--environment=Development" }, true)]
    [InlineData(new[] { "--Application:ValidateOnly=true", "--Application:ValidateOnly=true" }, true)]
    [InlineData(new[] { "-validate-only" }, false)]
    [InlineData(new[] { "positional" }, false)]
    [InlineData(new[] { "--BogusSwitch" }, false)]
    [InlineData(new[] { "--Application:DailyModee=false" }, false)]
    [InlineData(new[] { "--BogusSection:Key=1" }, false)]
    [InlineData(new[] { "--Application:ValidateOnly=true", "--Application:ValidateOnly=false" }, false)]
    [InlineData(new[] { "--Application:ListFilter=A", "--Application:ListFilter=B" }, false)]
    [InlineData(new[] { "--validate-only=garbage" }, false)]
    [InlineData(new[] { "--Application:ValidateOnly" }, false)] // trailing valueless known key: fail closed
    [InlineData(new[] { "--Sql:BatchSize" }, false)] // trailing valueless known key: fail closed
    [InlineData(new[] { "--Application:ValidateOnly", "--Application:ListFilter=A" }, false)] // value is another switch
    public void TryValidateSwitches_FailClosedOnMistypedOrUnknownSwitches(string[] args, bool expectedValid)
    {
        string[] normalized = Program.NormalizeArgs(args);

        bool valid = Program.TryValidateSwitches(normalized, out string? error);

        valid.Should().Be(expectedValid, $"error was: {error}");
    }

    [Fact]
    public void TryValidateSwitches_SpaceSeparatedValueForm_StillValid()
    {
        // The legitimate --Key value form must keep working after the
        // trailing-valueless hardening.
        Program.TryValidateSwitches(["--Sql:BatchSize", "500"], out string? error)
            .Should().BeTrue($"error was: {error}");
        Program.TryValidateSwitches(["--contentroot", "/srv/spo2sql"], out error)
            .Should().BeTrue($"error was: {error}");
    }

    [Fact]
    public void NormalizeArgs_SetupSecretsFalseToken_IsDroppedNotRejected()
    {
        string[] normalized = Program.NormalizeArgs(["--setup-secrets=false"]);

        normalized.Should().BeEmpty();
        Program.TryValidateSwitches(normalized, out _).Should().BeTrue();
    }
}

public class ListFilterTests
{
    private static ListConfiguration List() => new()
    {
        Name = "Invoices",
        SharepointList = "Lists/Invoices",
        Ignore = false
    };

    [Theory]
    [InlineData(null, true)]
    [InlineData("Invoices", true)]
    [InlineData("invoices", true)]
    [InlineData("Lists/Invoices", true)]
    [InlineData("/lists/invoices/", true)]
    [InlineData("Tasks", false)]
    public void MatchesListFilter_NamePathAndNull(string? filter, bool expected)
    {
        Application.MatchesListFilter(List(), filter).Should().Be(expected);
    }

    [Theory]
    [InlineData(null, true)]
    [InlineData("Invoices", true)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void ValidateListFilter_EmptyIsErrorUnsetAndValueAreOk(string? filter, bool valid)
    {
        string? error = Application.ValidateListFilter(filter);
        (error == null).Should().Be(valid);
        if (!valid)
        {
            error.Should().Contain("ListFilter");
        }
    }
}

public class CheckMappedFieldsTests
{
    private static Dictionary<string, ColumnMapping> Mappings(params string[] sourcesIgnored) =>
        sourcesIgnored.ToDictionary(
            s => s.TrimEnd('!'),
            s => new ColumnMapping
            {
                Source = s.TrimEnd('!'),
                Destination = s.TrimEnd('!'),
                Ignore = s.EndsWith('!')
            },
            StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void AllFieldsPresentAndWritable_HasNoErrors()
    {
        var types = new Dictionary<string, string> { ["Title"] = "Text", ["Amount"] = "Currency" };

        Application.CheckMappedFields(Mappings("Title", "Amount"), types).Should().BeEmpty();
    }

    [Fact]
    public void MissingField_IsReported()
    {
        var types = new Dictionary<string, string> { ["Title"] = "Text" };

        Application.CheckMappedFields(Mappings("Title", "Ghost"), types)
            .Should().ContainSingle().Which.Should().Contain("'Ghost'").And.Contain("does not exist");
    }

    [Fact]
    public void ComputedField_IsReported()
    {
        var types = new Dictionary<string, string> { ["Calc"] = "Computed" };

        Application.CheckMappedFields(Mappings("Calc"), types)
            .Should().ContainSingle().Which.Should().Contain("Computed");
    }

    [Fact]
    public void IgnoredMissingField_IsSkipped()
    {
        Application.CheckMappedFields(Mappings("Ghost!"), new Dictionary<string, string>())
            .Should().BeEmpty();
    }

    [Fact]
    public void NullMappings_HasNoErrors()
    {
        Application.CheckMappedFields(null, new Dictionary<string, string>()).Should().BeEmpty();
    }
}

public class MaskConnectionStringTests
{
    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void EmptyConnectionString_IsReportedAsNotConfigured(string connectionString)
    {
        Application.MaskConnectionString(connectionString)
            .Should().Contain("not configured");
    }

    [Fact]
    public void ConnectionStringWithPassword_ShowsOnlyServerAndHidesCredentials()
    {
        string masked = Application.MaskConnectionString(
            "Server=sql01;Database=SPO2SQL;User Id=spo2sql;Password=TopSecret123;");

        masked.Should().Contain("Data Source=sql01");
        masked.Should().Contain("credentials hidden");
        masked.Should().NotContain("TopSecret123");
        masked.Should().NotContain("spo2sql");
        masked.Should().NotContain("Password");
    }

    [Fact]
    public void ConnectionStringWithServerSubstringInValue_LeaksNothing()
    {
        // The masker must parse with the connection-string tokenizer, not a
        // regex: a value containing a literal "Server=" must not be echoed.
        string masked = Application.MaskConnectionString(
            "Password=p;Server=q;Server=sql01;User Id=spo2sql;Password=TopSecret123;");

        masked.Should().Contain("Data Source=sql01");
        masked.Should().Contain("credentials hidden");
        masked.Should().NotContain("TopSecret123");
        masked.Should().NotContain("spo2sql");
        masked.Should().NotContain("Server=q");
    }

    [Fact]
    public void UnparseableConnectionString_LeaksNothing()
    {
        string masked = Application.MaskConnectionString("totally-bogus-value");

        masked.Should().NotContain("totally-bogus-value");
    }
}

public class ConnectionStringPolicyTests
{
    // Evaluator inputs are the values Application.ValidateSqlEncryption reads
    // from its SqlConnectionStringBuilder (Encrypt, TrustServerCertificate,
    // IntegratedSecurity, UserID, Password).
    private static string? Policy(
        bool encrypt = true,
        bool trustServerCertificate = false,
        bool integratedSecurity = false,
        string? userId = null,
        string? password = null,
        bool enforceEncryption = true,
        bool useAzureIdentity = false) =>
        Application.EvaluateConnectionStringPolicy(
            encrypt, trustServerCertificate, integratedSecurity,
            userId, password, enforceEncryption, useAzureIdentity);

    [Fact]
    public void ValidSecureValues_Pass()
    {
        Policy().Should().BeNull();
    }

    [Fact]
    public void EncryptDisabled_WhenEnforced_IsError()
    {
        Policy(encrypt: false).Should().Contain("Encrypt=true");
    }

    [Fact]
    public void TrustServerCertificate_WhenEnforced_IsError()
    {
        Policy(trustServerCertificate: true).Should().Contain("Encrypt=true");
    }

    [Fact]
    public void EncryptDisabled_WhenNotEnforced_Passes()
    {
        Policy(encrypt: false, enforceEncryption: false).Should().BeNull();
    }

    [Fact]
    public void AzureIdentity_WithPassword_IsError()
    {
        Policy(userId: "spo2sql", password: "secret", useAzureIdentity: true)
            .Should().Contain("passwordless");
    }

    [Fact]
    public void AzureIdentity_WithIntegratedSecurity_IsError()
    {
        Policy(integratedSecurity: true, useAzureIdentity: true)
            .Should().Contain("Integrated Security");
    }

    [Fact]
    public void AzureIdentity_WithoutCredentials_Passes()
    {
        Policy(useAzureIdentity: true).Should().BeNull();
    }
}
