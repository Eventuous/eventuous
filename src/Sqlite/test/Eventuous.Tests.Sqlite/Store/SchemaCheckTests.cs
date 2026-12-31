using Eventuous.Sql.Base;
using Eventuous.Sqlite;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Eventuous.Tests.Sqlite.Store;

public sealed class SchemaCheckTests : IDisposable {
    readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("eventuous_test_");
    readonly LogCollector  _log       = new();
    readonly string        _connectionString;

    public SchemaCheckTests() => _connectionString = $"Data Source={Path.Combine(_directory.FullName, "test.db")}";

    [Test]
    [Category("Store")]
    public async Task ShouldStartWithCurrentVersion() {
        await CreateSchema();

        await Start();

        await Assert.That(_log.Messages(LogLevel.Warning)).IsEmpty();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStartWithNewerVersion() {
        await CreateSchema();
        await Execute("INSERT INTO eventuous_schema_versions (version, name) VALUES (99, 'Future')");

        await Start();

        await Assert.That(_log.Messages(LogLevel.Warning).Single()).Contains("99");
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailWithOlderVersion() {
        await CreateSchema();
        await Execute("DELETE FROM eventuous_schema_versions");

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
        await Execute((await SchemaMigrationTests.ReadLegacySchema()).Replace("__schema__", Schema.DefaultSchema));

        var exception = await Assert.That(() => Start()).Throws<SchemaVersionException>();

        await Assert.That(exception!.DatabaseVersion).IsEqualTo(0);
        await Assert.That(exception.Message).Contains("has no version");
        await Assert.That(exception.Message).Contains("Schema.CreateSchema");
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStartWhenDatabaseIsUnavailable() {
        await Start($"Data Source={Path.Combine(_directory.FullName, "missing", "test.db")}");

        await Assert.That(_log.Messages(LogLevel.Warning).Length).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStopCheckWhenCancelled() {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.That(() => Start(token: cts.Token)).Throws<OperationCanceledException>();
    }

    public void Dispose() {
        using (var connection = new SqliteConnection(_connectionString)) SqliteConnection.ClearPool(connection);

        _directory.Delete(true);
    }

    Task Start(string? connectionString = null, CancellationToken token = default)
        => new SchemaInitializer(new() { ConnectionString = connectionString ?? _connectionString }, _log).StartAsync(token);

    Task CreateSchema() => new Schema().CreateSchema(_connectionString, null, CancellationToken.None);

    async Task Execute(string sql) {
        await using var connection = await ConnectionFactory.GetConnection(_connectionString, CancellationToken.None);
        await using var command    = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }
}
