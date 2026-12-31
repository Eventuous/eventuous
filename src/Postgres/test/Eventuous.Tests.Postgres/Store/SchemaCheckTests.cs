using Eventuous.Postgresql;
using Eventuous.Sql.Base;
using Eventuous.Sut.Domain;
using Eventuous.TestHelpers;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Postgres.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;

namespace Eventuous.Tests.Postgres.Store;

[ClassDataSource<PostgresServer>(Shared = SharedType.PerClass)]
public class SchemaCheckTests(PostgresServer server) {
    const string UnreadableMessage =
        "Unable to read the version of database schema 'eventuous'. Grant USAGE on schema eventuous and SELECT on eventuous.schema_versions to the application's user.";

    readonly LogCollector _log = new();

    SchemaTestDatabase _database = null!;

    [Before(Test)]
    public async Task CreateDatabase() => _database = new(await server.CreateDatabase());

    [After(Test)]
    public async Task CloseDatabase() => await _database.DisposeAsync();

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
        await _database.Execute("insert into eventuous.schema_versions (version, name) values (99, 'Future')");

        await Start();

        await Assert.That(_log.Messages(LogLevel.Warning).Single()).Contains("99");
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailWithOlderVersion() {
        await _database.CreateSchema(new());
        await _database.Execute("delete from eventuous.schema_versions where version > 1");

        var exception = await Assert.That(() => Start()).Throws<SchemaVersionException>();

        await Assert.That(exception!.Schema).IsEqualTo("eventuous");
        await Assert.That(exception.DatabaseVersion).IsEqualTo(1);
        await Assert.That(exception.RequiredVersion).IsEqualTo(2);
        await Assert.That(exception.Message).IsEqualTo(
            "Database schema 'eventuous' has version 1, but the application needs version 2. Run Schema.CreateSchema from a deployment step, or set InitializeDatabase to true."
        );
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailWithEmptyVersionTable() {
        await _database.CreateSchema(new());
        await _database.Execute("delete from eventuous.schema_versions");

        var exception = await Assert.That(() => Start()).Throws<SchemaVersionException>();

        await Assert.That(exception!.DatabaseVersion).IsEqualTo(0);
        await Assert.That(exception.RequiredVersion).IsEqualTo(2);
        await Assert.That(exception.Message).Contains("has version 0");
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailWithoutVersion() {
        await _database.CreateLegacySchema();

        var exception = await Assert.That(() => Start()).Throws<SchemaVersionException>();

        await Assert.That(exception!.DatabaseVersion).IsEqualTo(0);
        await Assert.That(exception.Message).IsEqualTo(
            "Database schema 'eventuous' has no version, but the application needs version 2. Run Schema.CreateSchema from a deployment step, or set InitializeDatabase to true."
        );
    }

    [Test]
    [Category("Store")]
    [Arguments("Host=localhost;Port=1")]
    [Arguments("Host=database.invalid")]
    // Reserved for documentation, so nothing responds
    [Arguments("Host=192.0.2.1;Timeout=1")]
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

    [Test]
    [Category("Store")]
    public async Task ShouldCheckVersionWithLimitedUser() {
        await _database.CreateSchema(new());
        var connectionString = await CreateUser();
        await _database.Execute($"grant usage on schema eventuous to {new NpgsqlConnectionStringBuilder(connectionString).Username}");

        await Start(connectionString);
        await Assert.That(_log.Messages(LogLevel.Warning)).IsEmpty();

        await _database.Execute("revoke select on eventuous.schema_versions from public");
        // The scripts must not grant it again
        await _database.CreateSchema(new());

        var exception = await Assert.That(() => Start(connectionString)).Throws<SchemaVersionException>();

        await Assert.That(exception!.DatabaseVersion).IsNull();
        await Assert.That(exception.Message).IsEqualTo(UnreadableMessage);
        await Assert.That(exception.InnerException).IsTypeOf<PostgresException>();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailWithoutSchemaPermission() {
        await _database.CreateSchema(new());
        var connectionString = await CreateUser();

        var exception = await Assert.That(() => Start(connectionString)).Throws<SchemaVersionException>();

        await Assert.That(exception!.DatabaseVersion).IsNull();
        await Assert.That(exception.Message).IsEqualTo(UnreadableMessage);
    }

    [Test]
    [Category("Store")]
    [MatrixDataSource]
    public async Task ShouldUseRegisteredDataSource(
            [Matrix(true, false)] bool initializeDatabase,
            [Matrix(ServiceLifetime.Singleton, ServiceLifetime.Scoped, ServiceLifetime.Transient)] ServiceLifetime dataSourceLifetime
        ) {
        if (!initializeDatabase) await _database.CreateSchema(new());

        using var host = BuildHost(initializeDatabase, dataSourceLifetime);
        await host.StartAsync();

        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
        await Assert.That(_log.Entries.Any(x => x.Message.Contains("Unable to check"))).IsFalse();

        // The initializer must not dispose a data source that it doesn't own
        await using var scope      = host.Services.CreateAsyncScope();
        var             dataSource = scope.ServiceProvider.GetRequiredService<NpgsqlDataSource>();
        await new Schema().CheckVersion(dataSource, null);
        await host.StopAsync();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldUseConnectionStringWithoutRegisteredDataSource() {
        await using var provider = new ServiceCollection().BuildServiceProvider();
        var             options  = new PostgresStoreOptions { ConnectionString = _database.ConnectionString, InitializeDatabase = true };

        await new SchemaInitializer(options, provider, _log).StartAsync(CancellationToken.None);

        await Assert.That(await _database.GetVersion()).IsEqualTo(2);
    }

    /// <summary>
    /// The data source of the store has to know the types that the migration created
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldAppendAfterHostCreatesSchema() {
        var typeMapper = new TypeMapper();
        typeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);

        using var host = BuildHost(
            true,
            ServiceLifetime.Singleton,
            services => services.AddSingleton<IEventSerializer>(new DefaultEventSerializer(TestPrimitives.DefaultOptions, typeMapper))
        );
        await host.StartAsync();

        var store  = host.Services.GetRequiredService<PostgresStore>();
        var stream = Helpers.GetStreamName();
        await store.AppendEvents(stream, ExpectedStreamVersion.NoStream, [new(Guid.NewGuid(), Helpers.CreateEvent(), new())], CancellationToken.None);

        var events = await store.ReadEvents(stream, StreamReadPosition.Start, 10, true, CancellationToken.None);
        await Assert.That(events.Length).IsEqualTo(1);
        await host.StopAsync();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldStopHostWithoutVersion() {
        using var host = BuildHost(false, ServiceLifetime.Singleton);

        await Assert.That(() => host.StartAsync()).Throws<SchemaVersionException>();
    }

    /// <summary>
    /// Creates a user without any permissions
    /// </summary>
    /// <returns>Its connection string</returns>
    async Task<string> CreateUser() {
        // Roles belong to the server, not to the database
        var user = $"limited_{Guid.NewGuid():N}";
        await _database.Execute($"create role {user} login password 'limited'");

        return new NpgsqlConnectionStringBuilder(_database.ConnectionString) { Username = user, Password = "limited" }.ConnectionString;
    }

    /// <summary>
    /// Only the registered data source has the right password
    /// </summary>
    IHost BuildHost(bool initializeDatabase, ServiceLifetime dataSourceLifetime, Action<IServiceCollection>? configure = null) {
        var connectionString = new NpgsqlConnectionStringBuilder(_database.ConnectionString);
        var password         = connectionString.Password;
        connectionString.Password = "wrong";

        return new HostBuilder()
            .ConfigureServices(services => {
                    services.AddSingleton<ILoggerFactory>(_log);
                    configure?.Invoke(services);

                    services.AddEventuousPostgres(
                        connectionString.ConnectionString,
                        initializeDatabase: initializeDatabase,
                        configureBuilder: (_, builder) => builder.ConnectionStringBuilder.Password = password,
                        dataSourceLifetime: dataSourceLifetime
                    );
                }
            )
            .Build();
    }

    Task Start(string? connectionString = null, CancellationToken token = default)
        => new SchemaInitializer(new() { ConnectionString = connectionString ?? _database.ConnectionString }, _log).StartAsync(token);
}
