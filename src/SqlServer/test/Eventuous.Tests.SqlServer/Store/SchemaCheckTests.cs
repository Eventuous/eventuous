using Eventuous.Sql.Base;
using Eventuous.SqlServer;
using Eventuous.Tests.SqlServer.Fixtures;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Eventuous.Tests.SqlServer.Store;

[ClassDataSource<SqlServerInstance>(Shared = SharedType.PerClass)]
public class SchemaCheckTests(SqlServerInstance server) {
    readonly LogCollector _log = new();

    SchemaTestDatabase _database = null!;

    [Before(Test)]
    public async Task CreateDatabase() => _database = new(await server.CreateDatabase());

    [Test]
    [Category("Store")]
    public async Task ShouldStartWithCurrentVersion() {
        await _database.CreateSchema(new());

        await Start();

        await Assert.That(_log.Messages(LogLevel.Warning)).IsEmpty();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStartWithNewerVersion() {
        await _database.CreateSchema(new());
        await _database.Execute("INSERT INTO eventuous.SchemaVersions ([Version], [Name]) VALUES (99, N'Future')");

        await Start();

        await Assert.That(_log.Messages(LogLevel.Warning).Single()).Contains("99");
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailWithOlderVersion() {
        await _database.CreateSchema(new());
        await _database.Execute("DELETE FROM eventuous.SchemaVersions");

        var exception = await Assert.That(() => Start()).Throws<SchemaVersionException>();

        await Assert.That(exception!.Schema).IsEqualTo("eventuous");
        await Assert.That(exception.DatabaseVersion).IsEqualTo(0);
        await Assert.That(exception.RequiredVersion).IsEqualTo(1);
        await Assert.That(exception.Message).IsEqualTo(
            "Database schema 'eventuous' has version 0, but the application needs version 1. Run Schema.CreateSchema from a deployment step, or set InitializeDatabase to true."
        );
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailWithoutVersion() {
        await _database.CreateLegacySchema();

        var exception = await Assert.That(() => Start()).Throws<SchemaVersionException>();

        await Assert.That(exception!.DatabaseVersion).IsEqualTo(0);
        await Assert.That(exception.Message).IsEqualTo(
            "Database schema 'eventuous' has no version, but the application needs version 1. Run Schema.CreateSchema from a deployment step, or set InitializeDatabase to true."
          + " If the scripts have already run, grant SELECT on eventuous.SchemaVersions to the application's user."
        );
    }

    [Test]
    [Category("Store")]
    [Arguments("Server=localhost,1;Connect Timeout=1")]
    [Arguments("Server=database.invalid;Connect Timeout=1")]
    // Reserved for documentation, so nothing responds
    [Arguments("Server=192.0.2.1;Connect Timeout=1")]
    public async Task ShouldStartWhenDatabaseIsUnavailable(string connectionString) {
        await Start(connectionString);

        await Assert.That(_log.Messages(LogLevel.Warning).Length).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStopCheckWhenCancelled() {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(() => Start(token: cts.Token)).Throws<OperationCanceledException>();
    }

    /// <summary>
    /// A command that is cancelled while it runs can fail with a SqlException, which must not count as an unavailable database
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldStopRunningCheckWhenCancelled() {
        await _database.CreateSchema(new());

        await using var connection  = await _database.Open();
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command     = new SqlCommand("DELETE FROM eventuous.SchemaVersions WITH (TABLOCKX)", connection, transaction);
        await command.ExecuteNonQueryAsync();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));

        await Assert.That(() => Start(token: cts.Token).WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();
        await Assert.That(_log.Messages(LogLevel.Warning)).IsEmpty();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldCheckVersionWithLimitedUser() {
        await _database.CreateSchema(new());
        // Logins belong to the server, not to the database
        var user     = $"limited_{Guid.NewGuid():N}";
        var password = $"Aa1!{Guid.NewGuid():N}";

        await _database.Execute(
            $"""
             CREATE LOGIN {user} WITH PASSWORD = '{password}';
             CREATE USER {user} FOR LOGIN {user};
             DECLARE @grants NVARCHAR(MAX) = (
                 SELECT STRING_AGG(CONCAT(N'GRANT EXECUTE ON eventuous.', QUOTENAME(name), N' TO {user};'), N' ')
                 FROM sys.procedures WHERE schema_id = SCHEMA_ID('eventuous')
             );
             EXEC (@grants);
             """
        );
        var connectionString = new SqlConnectionStringBuilder(_database.ConnectionString) { UserID = user, Password = password }.ConnectionString;

        await Start(connectionString);
        await Assert.That(_log.Messages(LogLevel.Warning)).IsEmpty();

        await _database.Execute("REVOKE SELECT ON eventuous.SchemaVersions FROM public");
        // The scripts must not grant it again
        await _database.CreateSchema(new());

        // The table is hidden from the user
        var hidden = await Assert.That(() => Start(connectionString)).Throws<SchemaVersionException>();
        await Assert.That(hidden!.DatabaseVersion).IsEqualTo(0);
        await Assert.That(hidden.Message).Contains("grant SELECT");

        // The user can see that the table exists, but can't read it
        await _database.Execute($"GRANT VIEW DEFINITION ON eventuous.SchemaVersions TO {user}");
        var denied = await Assert.That(() => Start(connectionString)).Throws<SchemaVersionException>();
        await Assert.That(denied!.DatabaseVersion).IsNull();
        await Assert.That(denied.Message).Contains("Grant SELECT on eventuous.SchemaVersions");
        await Assert.That(denied.InnerException).IsTypeOf<SqlException>();

        // SQL Server reports a different error for a single column
        await _database.Execute($"GRANT SELECT ON eventuous.SchemaVersions TO {user}; DENY SELECT ON eventuous.SchemaVersions ([Version]) TO {user};");
        var deniedColumn = await Assert.That(() => Start(connectionString)).Throws<SchemaVersionException>();
        await Assert.That(deniedColumn!.DatabaseVersion).IsNull();
        await Assert.That((deniedColumn.InnerException as SqlException)!.Number).IsEqualTo(230);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStopHostWithoutVersion() {
        using var host = new HostBuilder()
            .ConfigureServices(services => services.AddEventuousSqlServer(_database.ConnectionString))
            .Build();

        await Assert.That(() => host.StartAsync()).Throws<SchemaVersionException>();
    }

    Task Start(string? connectionString = null, CancellationToken token = default)
        => new SchemaInitializer(new() { ConnectionString = connectionString ?? _database.ConnectionString }, _log).StartAsync(token);
}
