using Eventuous.Postgresql;
using Eventuous.Sql.Base;
using Eventuous.Sql.Base.Migrations;
using Eventuous.Sut.Domain;
using Eventuous.TestHelpers;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Postgres.Fixtures;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Eventuous.Tests.Postgres.Store;

[ClassDataSource<PostgresServer>(Shared = SharedType.PerClass)]
public class SchemaMigrationTests(PostgresServer server) {
    const string ScriptsHash = "EF408E0D43B28E1050CFAEDD4DB2D203D2216D85AB6F15CCD746FEAE6FE37837";

    static readonly SchemaScripts Loaded = SchemaScripts.Load(typeof(Schema).Assembly);

    static readonly SchemaMigration CreateX = new(
        3,
        "CreateX",
        "create table __schema__.x (id integer); insert into __schema__.schema_versions (version, name) values (3, 'CreateX');"
    );

    SchemaTestDatabase _database = null!;

    [Before(Test)]
    public async Task CreateDatabase() => _database = new(await server.CreateDatabase());

    [After(Test)]
    public async Task CloseDatabase() => await _database.DisposeAsync();

    [Test]
    [Category("Store")]
    public async Task ShouldCreateSchemaOnce() {
        var schema = new Schema();

        await _database.CreateSchema(schema);
        var first = await GetVersions();
        await Task.Delay(20);
        await _database.CreateSchema(schema);
        var second = await GetVersions();

        await Assert.That(first.Select(x => (x.Version, x.Name)).SequenceEqual([(1, "Baseline"), (2, "DropEventsStreamIndex")])).IsTrue();
        await Assert.That(second.SequenceEqual(first)).IsTrue();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldUpgradeLegacyDatabase() {
        await _database.CreateLegacySchema();
        var before = await GetMessages();

        await _database.CreateSchema(new());

        await Assert.That(before.Length).IsEqualTo(2);
        await Assert.That((await GetMessages()).SequenceEqual(before)).IsTrue();
        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
        // 0.17.1 didn't lock the stream
        await Assert.That(await _database.Query<string>("select pg_get_functiondef('eventuous.truncate_stream'::regproc)")).Contains("for update");

        await AppendEvent(1);

        var after = await GetMessages();
        await Assert.That(after.Length).IsEqualTo(3);
        await Assert.That(after[..2].SequenceEqual(before)).IsTrue();
        await Assert.That(after[2].StreamPosition).IsEqualTo(2);
    }

    /// <summary>
    /// Before 0.16.0, append_events had four parameters. Next to the current function, which has a default value for the fifth one,
    /// it makes the call of the store ambiguous.
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldAppendAfterUpgradeFromOldFunctionSignature() {
        await _database.CreateLegacySchema("0.15.2");
        var before = await GetMessages();

        await _database.CreateSchema(new());
        await AppendEvent(1);

        var after = await GetMessages();
        await Assert.That(after.Length).IsEqualTo(3);
        await Assert.That(after[..2].SequenceEqual(before)).IsTrue();
        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldAppendAfterOldInstanceRunsItsScripts() {
        await _database.CreateLegacySchema("0.15.2");
        await _database.CreateSchema(new());
        await _database.RunLegacyScripts("0.15.2");

        await _database.CreateSchema(new());
        await AppendEvent(1);

        await Assert.That((await GetMessages()).Length).IsEqualTo(3);
        await Assert.That(await _database.Query<long>("select count(*) from pg_proc where proname = 'append_events'")).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldDropStreamIndex(bool legacy) {
        if (legacy) {
            await _database.CreateLegacySchema();
            await Assert.That(await _database.Exists("eventuous.events_stream_idx")).IsTrue();
        }

        await _database.CreateSchema(new());

        await Assert.That(await _database.Exists("eventuous.events_stream_idx")).IsFalse();

        await using var connection = await _database.DataSource.OpenConnectionAsync();
        await using var disable    = new NpgsqlCommand("set enable_seqscan = off", connection);
        await disable.ExecuteNonQueryAsync();
        await using var explain = new NpgsqlCommand("explain (format json) select * from eventuous.messages where stream_id = 1", connection);
        var             plan    = (string)(await explain.ExecuteScalarAsync())!;

        await Assert.That(plan.Contains("uq_messages_stream_id_and_stream_position") || plan.Contains("uq_stream_id_and_message_id")).IsTrue().Because(plan);
    }

    /// <summary>
    /// The upgrade must not hold a lock on the messages table while it waits for a stronger one, as that would be a deadlock
    /// with a transaction that has read messages and then adds some.
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldUpgradeWhileMessagesAreInUse() {
        await _database.CreateLegacySchema();

        await using var connection  = await _database.DataSource.OpenConnectionAsync();
        await using var transaction = await connection.BeginTransactionAsync();
        await using var read        = new NpgsqlCommand("select count(*) from eventuous.messages", connection, transaction);
        await read.ExecuteScalarAsync();

        var create = _database.CreateSchema(new());
        await WaitUntilBlocked(create);

        await using var write = new NpgsqlCommand(
            """
            insert into eventuous.streams (stream_name, version) values ('concurrent', 0);
            insert into eventuous.messages (message_id, message_type, stream_id, stream_position, json_data, created)
            select gen_random_uuid(), 'V1.Concurrent', stream_id, 0, '{}', now() from eventuous.streams where stream_name = 'concurrent';
            """,
            connection,
            transaction
        );
        await write.ExecuteNonQueryAsync();
        await transaction.CommitAsync();
        await create.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
        await Assert.That((await GetMessages()).Length).IsEqualTo(3);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldCreateSchemaWithSingleConnection() {
        var connectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString) { MaxPoolSize = 1, Timeout = 2 }.ConnectionString;
        await using var dataSource = NpgsqlDataSource.Create(connectionString);

        await new Schema().CreateSchema(dataSource, null);

        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRunNewMigrationOnce() {
        var schema = WithMigration(CreateX);

        await _database.CreateSchema(schema);
        await _database.CreateSchema(schema);

        await Assert.That(await _database.GetVersion()).IsEqualTo(3);
        await Assert.That(await _database.Exists("eventuous.x")).IsTrue();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRollBackFailedMigration() {
        await _database.CreateSchema(new());

        var schema = WithMigration(CreateX with { Sql = $"{CreateX.Sql} insert into missing_table values (1);" });

        var exception = await Assert.That(() => _database.CreateSchema(schema)).Throws<PostgresException>();

        await Assert.That(exception!.SqlState).IsEqualTo(PostgresErrorCodes.UndefinedTable);
        await Assert.That(await _database.Exists("eventuous.x")).IsFalse();
        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRejectMigrationWithoutVersionRow() {
        var schema = WithMigration(new(3, "Forgetful", "select 1;"));

        var exception = await Assert.That(() => _database.CreateSchema(schema)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("Forgetful");
        await Assert.That(await _database.SchemaExists()).IsFalse();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotChangeNewerDatabase() {
        await _database.CreateSchema(new());
        await _database.Execute("insert into eventuous.schema_versions (version, name) values (99, 'Future')");

        await _database.CreateSchema(new(Schema.DefaultSchema, new(Loaded.Migrations, [new("CreateY", "create table __schema__.y (id integer);")])));

        await Assert.That(await _database.Exists("eventuous.y")).IsFalse();
        await Assert.That(await _database.GetVersion()).IsEqualTo(99);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRunRoutinesEachTime() {
        await _database.Execute("create table runs (id integer)");
        var schema = new Schema(Schema.DefaultSchema, new(Loaded.Migrations, [new("Count", "insert into runs values (1);")]));

        await _database.CreateSchema(schema);
        await _database.CreateSchema(schema);

        await Assert.That(await _database.Query<long>("select count(*) from runs")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldRunConcurrently(bool legacy) {
        if (legacy) await _database.CreateLegacySchema();

        var schema = WithMigration(CreateX);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _database.CreateSchema(schema)));

        var versions = await GetVersions();
        await Assert.That(versions.Select(x => x.Version).SequenceEqual([1, 2, 3])).IsTrue();
        await Assert.That((await GetMessages()).Length).IsEqualTo(legacy ? 2 : 0);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStopWaitingWhenCancelled() {
        await using var connection  = await _database.DataSource.OpenConnectionAsync();
        await using var transaction = await HoldLock(connection);

        using var cts    = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var       log    = new LogCollector();
        var       create = new Schema().CreateSchema(_database.DataSource, log, cts.Token);

        await Assert.That(() => create.WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();

        await transaction.RollbackAsync();
        await Assert.That(await _database.SchemaExists()).IsFalse();
        await Assert.That(log.Messages(LogLevel.Critical)).IsEmpty();
        var cancelled = log.Entries.Single(x => x.Message == "Schema initialization was cancelled");
        await Assert.That(cancelled.Level).IsEqualTo(LogLevel.Information);
        await Assert.That(cancelled.Exception).IsNotNull();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldWaitUntilLockIsReleased() {
        await using var connection  = await _database.DataSource.OpenConnectionAsync();
        await using var transaction = await HoldLock(connection);

        var log    = new LogCollector();
        var create = new Schema().CreateSchema(_database.DataSource, log);

        await Task.Delay(TimeSpan.FromSeconds(1));
        await Assert.That(create.IsCompleted).IsFalse();
        await Assert.That(WaitMessages(log).Single()).Contains(Schema.DefaultSchema);

        await transaction.RollbackAsync();
        await create.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotReportWaitingWithoutOtherInstances() {
        var log = new LogCollector();

        await new Schema().CreateSchema(_database.DataSource, log);

        await Assert.That(WaitMessages(log)).IsEmpty();
        await Assert.That(log.Messages(LogLevel.Information).Count(x => x == "Creating schema eventuous")).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldKeepVersionsPerSchema() {
        var one = new Schema("one");
        var two = WithMigration(CreateX, "two");

        await _database.CreateSchema(one);
        await _database.CreateSchema(two);
        await _database.CreateSchema(one);

        await Assert.That(await _database.GetVersion("one")).IsEqualTo(2);
        await Assert.That(await _database.GetVersion("two")).IsEqualTo(3);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFindVersionTableWithMixedCaseName() {
        await _database.CreateSchema(WithMigration(CreateX, "MyApp"));
        // The scripts don't quote the name, so PostgreSQL converts it to lower case and this is the same schema
        await _database.CreateSchema(WithMigration(CreateX, "myapp"));
        await _database.CreateSchema(WithMigration(CreateX, "MyApp"));

        await Assert.That(await _database.GetVersion("MyApp")).IsEqualTo(3);
    }

    [Test]
    [Category("Store")]
    public async Task ScriptsShouldMatchVersion() {
        const string message = "Schema scripts changed. Add a migration with a new version, then update the version and hash in this test.";

        await Assert.That(Loaded.Version).IsEqualTo(2).Because(message);
        await Assert.That(Loaded.ComputeHash()).IsEqualTo(ScriptsHash).Because(message);
    }

    static Schema WithMigration(SchemaMigration extra, string name = Schema.DefaultSchema)
        => new(name, new([.. Loaded.Migrations, extra], Loaded.Routines));

    async Task AppendEvent(int expectedVersion) {
        var typeMapper = new TypeMapper();
        typeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);

        var builder = new NpgsqlDataSourceBuilder(_database.ConnectionString);
        builder.MapComposite<NewPersistedEvent>(Schema.GetStreamMessageTypeName());
        await using var dataSource = builder.Build();
        var store = new PostgresStore(dataSource, null, new DefaultEventSerializer(TestPrimitives.DefaultOptions, typeMapper));

        await store.AppendEvents(new("legacy"), new(expectedVersion), [new(Guid.NewGuid(), Helpers.CreateEvent(), new())], CancellationToken.None);
    }

    static string[] WaitMessages(LogCollector log) => [.. log.Messages(LogLevel.Information).Where(x => x.Contains("Waiting for another instance"))];

    static async Task<NpgsqlTransaction> HoldLock(NpgsqlConnection connection) {
        var transaction = await connection.BeginTransactionAsync();
        await using var command = new NpgsqlCommand("select pg_advisory_xact_lock(hashtext('eventuous_schema'))", connection, transaction);
        await command.ExecuteNonQueryAsync();

        return transaction;
    }

    async Task WaitUntilBlocked(Task migration) {
        const string sql = "select count(*) from pg_stat_activity where datname = current_database() and wait_event_type = 'Lock'";

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);

        while (await _database.Query<long>(sql) == 0) {
            if (migration.IsCompleted) await migration;
            if (migration.IsCompleted || DateTime.UtcNow > deadline) throw new InvalidOperationException("The migration didn't wait for the open transaction");

            await Task.Delay(20);
        }
    }

    Task<VersionRow[]> GetVersions()
        => _database.Read(
            "select version, name, applied from eventuous.schema_versions order by version",
            x => new VersionRow(x.GetInt32(0), x.GetString(1), x.GetDateTime(2))
        );

    Task<MessageRow[]> GetMessages()
        => _database.Read(
            """
            select global_position, message_id, message_type, stream_id, stream_position, json_data, json_metadata, created
            from eventuous.messages order by global_position
            """,
            x => new MessageRow(
                x.GetInt64(0),
                x.GetGuid(1),
                x.GetString(2),
                x.GetInt32(3),
                x.GetInt32(4),
                x.GetString(5),
                x.IsDBNull(6) ? null : x.GetString(6),
                x.GetDateTime(7)
            )
        );

    record VersionRow(int Version, string Name, DateTime Applied);

    record MessageRow(
            long     GlobalPosition,
            Guid     Id,
            string   Type,
            int      StreamId,
            int      StreamPosition,
            string   Data,
            string?  Metadata,
            DateTime Created
        );
}
