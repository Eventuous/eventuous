using Eventuous.Sql.Base.Migrations;
using Eventuous.SqlServer;
using Eventuous.Sut.Domain;
using Eventuous.TestHelpers;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.SqlServer.Fixtures;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;

namespace Eventuous.Tests.SqlServer.Store;

[ClassDataSource<SqlServerInstance>(Shared = SharedType.PerClass)]
public class SchemaMigrationTests(SqlServerInstance server) {
    const string ScriptsHash = "D17ED4396251157804505C0FC7F99B598E7808705E83FED8B54F42819A231A5E";

    static readonly SchemaScripts Loaded = SchemaScripts.Load(typeof(Schema).Assembly);

    static readonly SchemaMigration CreateX = new(
        2,
        "CreateX",
        "CREATE TABLE __schema__.X (Id INT); INSERT INTO __schema__.SchemaVersions ([Version], [Name]) VALUES (2, N'CreateX');"
    );

    SchemaTestDatabase _database = null!;

    [Before(Test)]
    public async Task CreateDatabase() => _database = new(await server.CreateDatabase());

    [Test]
    [Category("Store")]
    public async Task ShouldCreateSchemaOnce() {
        var schema = new Schema();

        await _database.CreateSchema(schema);
        var first = await GetVersions();
        await Task.Delay(20);
        await _database.CreateSchema(schema);
        var second = await GetVersions();

        await Assert.That(first.Select(x => (x.Version, x.Name)).SequenceEqual([(1, "Baseline")])).IsTrue();
        await Assert.That(second.SequenceEqual(first)).IsTrue();
        await Assert.That(await GetVersionTablePermissions()).IsEquivalentTo(["public SELECT GRANT"]);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldUpgradeLegacyDatabase() {
        await _database.CreateLegacySchema();

        await _database.Execute(
            """
            CREATE USER app WITHOUT LOGIN;
            GRANT EXECUTE ON eventuous.append_events TO app;
            GRANT EXECUTE ON TYPE::eventuous.StreamMessage TO app;
            """
        );
        var before = await GetMessages();

        await _database.CreateSchema(new());

        await Assert.That(before.Length).IsEqualTo(2);
        await Assert.That((await GetMessages()).SequenceEqual(before)).IsTrue();
        await Assert.That(await _database.GetVersion()).IsEqualTo(1);

        await Assert.That(await GetUserPermissions("app")).IsEquivalentTo([
            "append_events EXECUTE GRANT",
            "append_ordered_events EXECUTE GRANT",
            "OrderedStreamMessage EXECUTE GRANT",
            "StreamMessage EXECUTE GRANT"
        ]);

        var typeMapper = new TypeMapper();
        typeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);

        var store = new SqlServerStore(
            new() { ConnectionString = _database.ConnectionString },
            new DefaultEventSerializer(TestPrimitives.DefaultOptions, typeMapper)
        );

        await store.AppendEvents(new("legacy"), new(1), [new(Guid.NewGuid(), Helpers.CreateEvent(), new())], CancellationToken.None);

        var after = await GetMessages();
        await Assert.That(after.Length).IsEqualTo(3);
        await Assert.That(after[..2].SequenceEqual(before)).IsTrue();
        await Assert.That(after[2].StreamPosition).IsEqualTo(2);
    }

    /// <summary>
    /// A member of db_ddladmin can't create a schema that belongs to dbo, so an administrator has to do it first. The role also
    /// doesn't allow reading and writing data, which recording the version needs.
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldCreateNewSchemaAsDdlAdmin() {
        await _database.Execute("CREATE SCHEMA eventuous AUTHORIZATION dbo;");

        await _database.Execute(
            """
            CREATE USER deployer WITHOUT LOGIN;
            ALTER ROLE db_ddladmin ADD MEMBER deployer;
            ALTER ROLE db_datareader ADD MEMBER deployer;
            ALTER ROLE db_datawriter ADD MEMBER deployer;
            """
        );

        await using (var connection = await _database.Open()) {
            await Execute("EXECUTE AS USER = 'deployer';");
            await Execute(Loaded.Migrations[0].Sql.Replace("__schema__", Schema.DefaultSchema));
            await Execute("REVERT;");

            async Task Execute(string sql) {
                // ReSharper disable once AccessToDisposedClosure
                await using var command = new SqlCommand(sql, connection);
                await command.ExecuteNonQueryAsync();
            }
        }

        await Assert.That(await _database.GetVersion()).IsEqualTo(1);
        await Assert.That(await GetVersionTablePermissions()).IsEmpty();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRunNewMigrationOnce() {
        var schema = WithMigration(CreateX);

        await _database.CreateSchema(schema);
        await _database.CreateSchema(schema);

        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
        await Assert.That(await _database.Exists("eventuous.X")).IsTrue();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRollBackFailedMigration() {
        await _database.CreateSchema(new());

        var schema = WithMigration(CreateX with { Sql = $"{CreateX.Sql} INSERT INTO missing_table VALUES (1);" });

        var exception = await Assert.That(() => _database.CreateSchema(schema)).Throws<SqlException>();

        // Invalid object name
        await Assert.That(exception!.Number).IsEqualTo(208);
        await Assert.That(await _database.Exists("eventuous.X")).IsFalse();
        await Assert.That(await _database.GetVersion()).IsEqualTo(1);
    }

    /// <summary>
    /// SQL Server ends the transaction itself, so there's nothing left to roll back
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldReportOriginalError() {
        var schema = WithMigration(new(2, "Failing", "SET XACT_ABORT ON; THROW 50001, N'Migration failed', 1;"));
        var log    = new LogCollector();

        var exception = await Assert.That(() => schema.CreateSchema(_database.ConnectionString, log, CancellationToken.None)).Throws<SqlException>();

        await Assert.That(exception!.Number).IsEqualTo(50001);
        await Assert.That(log.Entries.Single(x => x.Level == LogLevel.Critical).Exception).IsSameReferenceAs(exception);
        await Assert.That(await _database.SchemaExists()).IsFalse();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRejectMigrationWithoutVersionRow() {
        var schema = WithMigration(new(2, "Forgetful", "SELECT 1;"));

        var exception = await Assert.That(() => _database.CreateSchema(schema)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("Forgetful");
        await Assert.That(await _database.SchemaExists()).IsFalse();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotChangeNewerDatabase() {
        await _database.CreateSchema(new());
        await _database.Execute("INSERT INTO eventuous.SchemaVersions ([Version], [Name]) VALUES (99, N'Future')");

        await _database.CreateSchema(new(Schema.DefaultSchema, new(Loaded.Migrations, [new("CreateY", "CREATE TABLE __schema__.Y (Id INT);")])));

        await Assert.That(await _database.Exists("eventuous.Y")).IsFalse();
        await Assert.That(await _database.GetVersion()).IsEqualTo(99);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRunRoutinesEachTime() {
        await _database.Execute("CREATE TABLE dbo.Runs (Id INT)");
        var schema = new Schema(Schema.DefaultSchema, new(Loaded.Migrations, [new("Count", "INSERT INTO dbo.Runs VALUES (1);")]));

        await _database.CreateSchema(schema);
        await _database.CreateSchema(schema);

        await Assert.That(await _database.Query<int>("SELECT COUNT(*) FROM dbo.Runs")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldRunConcurrently(bool legacy) {
        if (legacy) {
            await _database.CreateLegacySchema();

            await _database.Execute(
                """
                CREATE USER app WITHOUT LOGIN;
                CREATE USER denied WITHOUT LOGIN;
                GRANT EXECUTE ON eventuous.append_events TO app;
                GRANT EXECUTE ON TYPE::eventuous.StreamMessage TO app;
                DENY EXECUTE ON eventuous.append_events TO denied;
                DENY EXECUTE ON TYPE::eventuous.StreamMessage TO denied;
                """
            );
        }

        var schema = WithMigration(CreateX);

        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => _database.CreateSchema(schema)));

        var versions = await GetVersions();
        await Assert.That(versions.Select(x => x.Version).SequenceEqual([1, 2])).IsTrue();
        await Assert.That((await GetMessages()).Length).IsEqualTo(legacy ? 2 : 0);

        if (!legacy) return;

        await Assert.That(await GetUserPermissions("app")).IsEquivalentTo(ExpectedPermissions("GRANT"));
        await Assert.That(await GetUserPermissions("denied")).IsEquivalentTo(ExpectedPermissions("DENY"));

        static string[] ExpectedPermissions(string state) => [
            $"append_events EXECUTE {state}",
            $"append_ordered_events EXECUTE {state}",
            $"OrderedStreamMessage EXECUTE {state}",
            $"StreamMessage EXECUTE {state}"
        ];
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStopWaitingWhenCancelled() {
        await using var connection  = await _database.Open();
        await using var transaction = await HoldLock(connection);

        using var cts    = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var       log    = new LogCollector();
        var       create = new Schema().CreateSchema(_database.ConnectionString, log, cts.Token);

        var exception = await Assert.That(() => create.WaitAsync(TimeSpan.FromSeconds(5))).Throws<Exception>();

        // SqlClient can report a cancelled command either way
        await Assert.That(exception is OperationCanceledException or SqlException).IsTrue().Because(exception!.ToString());
        await Assert.That(cts.IsCancellationRequested).IsTrue();
        await Assert.That(WaitMessages(log).Length).IsEqualTo(1);

        await transaction.RollbackAsync();
        await Assert.That(await _database.SchemaExists()).IsFalse();
        await Assert.That(log.Messages(LogLevel.Critical)).IsEmpty();
        var cancelled = log.Entries.Single(x => x.Message == "Schema initialization was cancelled");
        await Assert.That(cancelled.Level).IsEqualTo(LogLevel.Information);
        await Assert.That(cancelled.Exception).IsNotNull();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotRetryWhenCancelled() {
        await using var connection  = await _database.Open();
        await using var transaction = await HoldLock(connection);

        using var cts         = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        var       log         = new LogCollector();
        var       initializer = new SchemaInitializer(new() { ConnectionString = _database.ConnectionString, InitializeDatabase = true }, log);

        await Assert.That(() => initializer.StartAsync(cts.Token).WaitAsync(TimeSpan.FromSeconds(5))).Throws<OperationCanceledException>();

        await Assert.That(log.Messages(LogLevel.Error)).IsEmpty();
        await Assert.That(log.Messages(LogLevel.Information).Count(x => x == "Creating schema eventuous")).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldWaitUntilLockIsReleased() {
        await using var connection  = await _database.Open();
        await using var transaction = await HoldLock(connection);

        var log    = new LogCollector();
        var create = new Schema().CreateSchema(_database.ConnectionString, log, CancellationToken.None);

        await Task.Delay(TimeSpan.FromSeconds(1));
        await Assert.That(create.IsCompleted).IsFalse();
        await Assert.That(WaitMessages(log).Single()).Contains(Schema.DefaultSchema);

        await transaction.RollbackAsync();
        await create.WaitAsync(TimeSpan.FromSeconds(10));

        await Assert.That(await _database.GetVersion()).IsEqualTo(1);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotReportWaitingWithoutOtherInstances() {
        var log = new LogCollector();

        await new Schema().CreateSchema(_database.ConnectionString, log, CancellationToken.None);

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

        await Assert.That(await _database.GetVersion("one")).IsEqualTo(1);
        await Assert.That(await _database.GetVersion("two")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFindVersionTableWithMixedCaseName() {
        await _database.CreateSchema(WithMigration(CreateX, "MyApp"));
        // The default collation ignores case, so this is the same schema
        await _database.CreateSchema(WithMigration(CreateX, "myapp"));
        await _database.CreateSchema(WithMigration(CreateX, "MyApp"));

        await Assert.That(await _database.GetVersion("MyApp")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldCreateSchemaWithCaseSensitiveCollation() {
        var database = new SchemaTestDatabase(await server.CreateDatabase("Latin1_General_100_CS_AS"));
        var schema   = WithMigration(CreateX, "MyApp");

        await database.CreateSchema(schema);
        await database.CreateSchema(schema);
        await schema.CheckVersion(database.ConnectionString, null, CancellationToken.None);

        await Assert.That(await database.GetVersion("MyApp")).IsEqualTo(2);
    }

    [Test]
    [Category("Store")]
    public async Task ScriptsShouldMatchVersion() {
        const string message = "Schema scripts changed. Add a migration with a new version, then update the version and hash in this test.";

        await Assert.That(Loaded.Version).IsEqualTo(1).Because(message);
        await Assert.That(Loaded.ComputeHash()).IsEqualTo(ScriptsHash).Because(message);
    }

    static Schema WithMigration(SchemaMigration extra, string name = Schema.DefaultSchema)
        => new(name, new([.. Loaded.Migrations, extra], Loaded.Routines));

    static string[] WaitMessages(LogCollector log) => [.. log.Messages(LogLevel.Information).Where(x => x.Contains("Waiting for another instance"))];

    static async Task<SqlTransaction> HoldLock(SqlConnection connection) {
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command = new SqlCommand(
            "EXEC sp_getapplock @Resource = N'Eventuous_schema', @LockMode = 'Exclusive', @LockOwner = 'Transaction';",
            connection,
            transaction
        );
        await command.ExecuteNonQueryAsync();

        return transaction;
    }

    Task<string[]> GetVersionTablePermissions()
        => _database.Read(
            """
            SELECT CONCAT(USER_NAME(grantee_principal_id), ' ', permission_name COLLATE DATABASE_DEFAULT, ' ', state_desc COLLATE DATABASE_DEFAULT)
            FROM sys.database_permissions WHERE class = 1 AND major_id = OBJECT_ID('eventuous.SchemaVersions')
            """,
            x => x.GetString(0)
        );

    Task<string[]> GetUserPermissions(string user)
        => _database.Read(
            $"""
             SELECT CONCAT(o.name, ' ', p.permission_name COLLATE DATABASE_DEFAULT, ' ', p.state_desc COLLATE DATABASE_DEFAULT)
             FROM sys.database_permissions p
             JOIN (
                 SELECT 1 AS class, object_id AS id, name FROM sys.objects
                 UNION ALL
                 SELECT 6, user_type_id, name FROM sys.table_types
             ) o ON o.class = p.class AND o.id = p.major_id
             WHERE p.grantee_principal_id = USER_ID('{user}')
             """,
            x => x.GetString(0)
        );

    Task<VersionRow[]> GetVersions()
        => _database.Read(
            "SELECT [Version], [Name], Applied FROM eventuous.SchemaVersions ORDER BY [Version]",
            x => new VersionRow(x.GetInt32(0), x.GetString(1), x.GetDateTime(2))
        );

    Task<MessageRow[]> GetMessages()
        => _database.Read(
            """
            SELECT GlobalPosition, MessageId, MessageType, StreamId, StreamPosition, JsonData, JsonMetadata, Created
            FROM eventuous.Messages ORDER BY GlobalPosition
            """,
            x => new MessageRow(
                x.GetInt64(0),
                x.GetGuid(1),
                x.GetString(2),
                x.GetInt32(3),
                x.GetInt32(4),
                x.GetString(5),
                x.GetString(6),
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
            string   Metadata,
            DateTime Created
        );
}
