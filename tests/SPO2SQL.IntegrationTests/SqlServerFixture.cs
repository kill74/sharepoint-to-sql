using Microsoft.Data.SqlClient;
using Xunit;

namespace SPO2SQL.IntegrationTests;

/// <summary>
/// Provides an isolated, throwaway SQL Server database for integration tests.
/// The server is configured through <c>SPO2SQL_TEST_SQL_CONNECTION</c>; when it is
/// not set the tests fail loudly (see <see cref="SkipIfUnavailable"/>) rather
/// than passing without executing any assertions.
/// </summary>
public sealed class SqlServerFixture : IAsyncLifetime
{
    public const string ConnectionVariable = "SPO2SQL_TEST_SQL_CONNECTION";

    private string? _adminConnectionString;
    private string _databaseName = string.Empty;

    public string? ConnectionString { get; private set; }

    public bool IsAvailable => ConnectionString != null;

    /// <summary>
    /// Fails loudly (never passes silently) when no SQL Server is configured,
    /// so a missing/misnamed environment variable in CI cannot turn the whole
    /// integration suite into green no-ops. xUnit v2 has no usable
    /// skip-from-test-body API, so this is an assertion failure by design;
    /// set <see cref="ConnectionVariable"/> to run the suite for real.
    /// </summary>
    public void SkipIfUnavailable()
    {
        Assert.True(
            IsAvailable,
            $"SQL integration tests require {ConnectionVariable} to be set " +
            "(see docs/OPERATIONS.md). Refusing to pass without running any assertions.");
    }

    public async Task InitializeAsync()
    {
        _adminConnectionString = Environment.GetEnvironmentVariable(ConnectionVariable);
        if (string.IsNullOrWhiteSpace(_adminConnectionString))
        {
            return;
        }

        _databaseName = $"spo2sql_test_{Guid.NewGuid():N}";

        await using var connection = new SqlConnection(_adminConnectionString);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE [{_databaseName}]";
        await command.ExecuteNonQueryAsync();

        var builder = new SqlConnectionStringBuilder(_adminConnectionString)
        {
            InitialCatalog = _databaseName,
            Pooling = false
        };
        ConnectionString = builder.ConnectionString;
    }

    public async Task DisposeAsync()
    {
        if (_adminConnectionString == null || _databaseName.Length == 0)
        {
            return;
        }

        SqlConnection.ClearAllPools();

        await using var connection = new SqlConnection(_adminConnectionString);
        await connection.OpenAsync();
        await using SqlCommand command = connection.CreateCommand();
        command.CommandText = $@"
IF DB_ID(N'{_databaseName}') IS NOT NULL
BEGIN
    ALTER DATABASE [{_databaseName}] SET SINGLE_USER WITH ROLLBACK IMMEDIATE;
    DROP DATABASE [{_databaseName}];
END";
        await command.ExecuteNonQueryAsync();
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SqlServerCollectionDefinition : ICollectionFixture<SqlServerFixture>
{
    public const string Name = "SqlServer";
}
