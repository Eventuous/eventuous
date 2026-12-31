using Eventuous.Sql.Base.Migrations;
using Eventuous.Sqlite;
using Eventuous.Sut.Domain;
using Eventuous.TestHelpers;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.Logging;

namespace Eventuous.Tests.Sqlite.Store;

public sealed class SchemaMigrationTests : IDisposable {
    const string ScriptsHash = "A3174A9FDAADD22840274D5BA828312110D8ACFB76B284E8663378E77678F884";

    static readonly SchemaScripts Loaded = SchemaScripts.Load(typeof(Schema).Assembly);

    static readonly SchemaMigration CreateX = new(
        2,
        "CreateX",
        "CREATE TABLE __schema___x (id INTEGER); INSERT INTO __schema___schema_versions (version, name) VALUES (2, 'CreateX');"
    );

    readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("eventuous_test_");
    readonly string        _connectionString;

    public SchemaMigrationTests() => _connectionString = $"Data Source={Path.Combine(_directory.FullName, "test.db")}";

    [Test]
    [Category("Store")]
    public async Task ShouldCreateSchemaOnce() {
        var schema = new Schema();

        await CreateSchema(schema);
        var first = await GetVersions();
        await Task.Delay(20);
        await CreateSchema(schema);
        var second = await GetVersions();

        await Assert.That(first.Length).IsEqualTo(1);
        await Assert.That((first[0].Version, first[0].Name)).IsEqualTo((1L, "Baseline"));
        await Assert.That(second.SequenceEqual(first)).IsTrue();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldUpgradeLegacyDatabase() {
        await CreateLegacyDatabase();
        var before = await GetMessages();

        await CreateSchema(new());

        await Assert.That(before.Length).IsEqualTo(2);
        await Assert.That((await GetMessages()).SequenceEqual(before)).IsTrue();
        await Assert.That(await GetVersion()).IsEqualTo(1);

        var typeMapper = new TypeMapper();
        typeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        var store = new SqliteStore(new() { ConnectionString = _connectionString }, new DefaultEventSerializer(TestPrimitives.DefaultOptions, typeMapper));

        await store.AppendEvents(new("legacy"), new(1), [new(Guid.NewGuid(), Helpers.CreateEvent(), new())], CancellationToken.None);

        var after = await GetMessages();
        await Assert.That(after.Length).IsEqualTo(3);
        await Assert.That(after[..2].SequenceEqual(before)).IsTrue();
        await Assert.That(after[2].StreamPosition).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRunNewMigrationOnce() {
        var schema = WithMigration(CreateX);

        await CreateSchema(schema);
        await CreateSchema(schema);

        await Assert.That(await GetVersion()).IsEqualTo(2);
        await Assert.That(await TableExists("eventuous_x")).IsTrue();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRollBackFailedMigration() {
        await CreateSchema(new());

        var schema = WithMigration(CreateX with { Sql = $"{CreateX.Sql} INSERT INTO missing_table VALUES (1);" });

        await Assert.That(() => CreateSchema(schema)).Throws<SqliteException>();
        await Assert.That(await TableExists("eventuous_x")).IsFalse();
        await Assert.That(await GetVersion()).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRejectMigrationWithoutVersionRow() {
        var schema = WithMigration(new(2, "Forgetful", "SELECT 1;"));

        var exception = await Assert.That(() => CreateSchema(schema)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("Forgetful");
        await Assert.That(await TableExists("eventuous_schema_versions")).IsFalse();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotChangeNewerDatabase() {
        await CreateSchema(new());
        await Execute("INSERT INTO eventuous_schema_versions (version, name) VALUES (99, 'Future')");

        await CreateSchema(new(Schema.DefaultSchema, new(Loaded.Migrations, [new("CreateY", "CREATE TABLE __schema___y (id INTEGER);")])));

        await Assert.That(await TableExists("eventuous_y")).IsFalse();
        await Assert.That(await GetVersion()).IsEqualTo(99);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRunRoutinesEachTime() {
        await Execute("CREATE TABLE runs (id INTEGER)");
        var schema = new Schema(Schema.DefaultSchema, new(Loaded.Migrations, [new("Count", "INSERT INTO runs VALUES (1);")]));

        await CreateSchema(schema);
        await CreateSchema(schema);

        await Assert.That(await Query<long>("SELECT COUNT(*) FROM runs")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldRunConcurrently(bool legacy) {
        if (legacy) await CreateLegacyDatabase();

        var schema = WithMigration(CreateX);

        // SQLite has no async I/O, so the calls only overlap on separate threads
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => CreateSchema(schema))));

        var versions = await GetVersions();
        await Assert.That(versions.Select(x => x.Version).SequenceEqual([1L, 2L])).IsTrue();
        await Assert.That((await GetMessages()).Length).IsEqualTo(legacy ? 2 : 0);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStopWaitingWhenCancelled() {
        await using var connection  = await ConnectionFactory.GetConnection(_connectionString, CancellationToken.None);
        await using var transaction = connection.BeginTransaction();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var token = cts.Token;

        // The wait blocks the thread, so it needs its own one for the time limit to work
        var log    = new LogCollector();
        var create = Task.Run(() => new Schema().CreateSchema(_connectionString, log, token), CancellationToken.None);

        await Assert.That(() => create.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();

        await transaction.RollbackAsync();
        await Assert.That(await Query<long>("SELECT COUNT(*) FROM sqlite_master")).IsEqualTo(0);
        await Assert.That(log.Messages(LogLevel.Critical)).IsEmpty();
        await Assert.That(log.Messages(LogLevel.Information)).Contains("Schema initialization was cancelled");
    }

    [Test]
    [Category("Store")]
    public async Task ShouldWaitUntilLockIsReleased() {
        await using var connection  = await ConnectionFactory.GetConnection(_connectionString, CancellationToken.None);
        await using var transaction = connection.BeginTransaction();

        var log    = new LogCollector();
        var create = Task.Run(() => new Schema().CreateSchema(_connectionString, log, CancellationToken.None));

        // Longer than a single attempt to start the transaction
        await Task.Delay(TimeSpan.FromSeconds(2.5));
        await Assert.That(create.IsCompleted).IsFalse();

        await transaction.RollbackAsync();
        await create.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(await GetVersion()).IsEqualTo(1);
        await Assert.That(log.Messages(LogLevel.Information).Count(x => x == "Waiting for another instance before creating schema eventuous")).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldLogFailureToStartTransaction() {
        var log = new LogCollector();
        // Starting a transaction fails, as the connection isn't open
        await using var connection = new SqliteConnection(_connectionString);
        var             migrator   = new SqliteSchemaMigrator(Schema.DefaultSchema, Loaded, log);

        await Assert.That(() => migrator.Migrate(connection, CancellationToken.None)).Throws<InvalidOperationException>();
        await Assert.That(log.Messages(LogLevel.Critical).Length).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldKeepVersionsPerSchema() {
        var one = new Schema("one");
        var two = WithMigration(CreateX, "two");

        await CreateSchema(one);
        await CreateSchema(two);
        await CreateSchema(one);

        await Assert.That(await GetVersion("one")).IsEqualTo(1);
        await Assert.That(await GetVersion("two")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFindVersionTableWithMixedCaseName() {
        await CreateSchema(WithMigration(CreateX, "MyApp"));
        // SQLite ignores the case of table names, so this is the same schema
        await CreateSchema(WithMigration(CreateX, "myapp"));
        await CreateSchema(WithMigration(CreateX, "MyApp"));

        await Assert.That(await GetVersion("MyApp")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldTreatEmptyVersionTableAsNoVersion() {
        await CreateSchema(new());
        await Execute("DELETE FROM eventuous_schema_versions");

        await CreateSchema(new());

        await Assert.That(await GetVersion()).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ScriptsShouldMatchVersion() {
        const string message = "Schema scripts changed. Add a migration with a new version, then update the version and hash in this test.";

        await Assert.That(Loaded.Version).IsEqualTo(1).Because(message);
        await Assert.That(Loaded.ComputeHash()).IsEqualTo(ScriptsHash).Because(message);
    }

    public void Dispose() {
        using (var connection = new SqliteConnection(_connectionString)) SqliteConnection.ClearPool(connection);

        _directory.Delete(true);
    }

    static Schema WithMigration(SchemaMigration extra, string name = Schema.DefaultSchema)
        => new(name, new([.. Loaded.Migrations, extra], Loaded.Routines));

    Task CreateSchema(Schema schema) => schema.CreateSchema(_connectionString, null, CancellationToken.None);

    internal static async Task<string> ReadLegacySchema() {
        var       assembly = typeof(SchemaMigrationTests).Assembly;
        var       resource = assembly.GetManifestResourceNames().Single(x => x.EndsWith("1_Schema.sql"));
        using var reader   = new StreamReader(assembly.GetManifestResourceStream(resource)!);

        return await reader.ReadToEndAsync();
    }

    async Task CreateLegacyDatabase() {
        await Execute((await ReadLegacySchema()).Replace("__schema__", Schema.DefaultSchema));

        await Execute(
            """
            INSERT INTO eventuous_streams (stream_id, stream_name, version) VALUES (1, 'legacy', 1);
            INSERT INTO eventuous_messages (message_id, message_type, stream_id, stream_position, json_data, json_metadata, created)
            VALUES ('7a4a4f3c-3d0f-4f0e-8a51-0b6f1a4d0001', 'V1.First', 1, 0, '{"a":1}', '{}', '2025-01-01T00:00:00.0000000Z'),
                   ('7a4a4f3c-3d0f-4f0e-8a51-0b6f1a4d0002', 'V1.Second', 1, 1, '{"a":2}', NULL, '2025-01-02T00:00:00.0000000Z');
            """
        );
    }

    Task<long> GetVersion(string schema = Schema.DefaultSchema) => Query<long>($"SELECT MAX(version) FROM {schema}_schema_versions");

    async Task<bool> TableExists(string name) => await Query<long>($"SELECT COUNT(*) FROM sqlite_master WHERE type = 'table' AND name = '{name}'") > 0;

    Task<VersionRow[]> GetVersions()
        => Read("SELECT version, name, applied FROM eventuous_schema_versions ORDER BY version", x => new VersionRow(x.GetInt64(0), x.GetString(1), x.GetString(2)));

    Task<MessageRow[]> GetMessages()
        => Read(
            """
            SELECT global_position, message_id, message_type, stream_id, stream_position, json_data, json_metadata, created
            FROM eventuous_messages ORDER BY global_position
            """,
            x => new MessageRow(
                x.GetInt64(0),
                x.GetString(1),
                x.GetString(2),
                x.GetInt64(3),
                x.GetInt64(4),
                x.GetString(5),
                x.IsDBNull(6) ? null : x.GetString(6),
                x.GetString(7)
            )
        );

    async Task<T[]> Read<T>(string sql, Func<SqliteDataReader, T> map) {
        await using var connection = await ConnectionFactory.GetConnection(_connectionString, CancellationToken.None);
        await using var command    = new SqliteCommand(sql, connection);
        await using var reader     = await command.ExecuteReaderAsync();

        var rows = new List<T>();
        while (await reader.ReadAsync()) rows.Add(map(reader));

        return [.. rows];
    }

    async Task<T> Query<T>(string sql) => (await Read(sql, x => x.GetFieldValue<T>(0)))[0];

    async Task Execute(string sql) {
        await using var connection = await ConnectionFactory.GetConnection(_connectionString, CancellationToken.None);
        await using var command    = new SqliteCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    record VersionRow(long Version, string Name, string Applied);

    record MessageRow(
            long    GlobalPosition,
            string  Id,
            string  Type,
            long    StreamId,
            long    StreamPosition,
            string  Data,
            string? Metadata,
            string  Created
        );
}
