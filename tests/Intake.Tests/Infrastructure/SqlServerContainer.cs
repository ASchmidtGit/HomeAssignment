// Must sit in the root test namespace: NUnit applies a SetUpFixture only to its own namespace and below.
using Testcontainers.MsSql;

namespace Intake.Tests;

/// <summary>
/// One real SQL Server container for the whole test run. Tests use the real engine,
/// never an in-memory substitute; isolation comes from unique data per test.
/// </summary>
[SetUpFixture]
public sealed class SqlServerContainer
{
    private static MsSqlContainer? _container;

    public static string ConnectionString =>
        new Microsoft.Data.SqlClient.SqlConnectionStringBuilder(
            (_container ?? throw new InvalidOperationException("SQL Server container is not running.")).GetConnectionString())
        {
            InitialCatalog = "IntakeTests",
        }.ConnectionString;

    [OneTimeSetUp]
    public async Task StartAsync()
    {
        _container = new MsSqlBuilder("mcr.microsoft.com/mssql/server:2022-latest").Build();
        await _container.StartAsync();
    }

    [OneTimeTearDown]
    public async Task StopAsync()
    {
        if (_container is not null)
        {
            await _container.DisposeAsync();
        }
    }
}
