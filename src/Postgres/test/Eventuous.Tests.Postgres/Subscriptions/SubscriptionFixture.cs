using Eventuous.Postgresql;
using Eventuous.Postgresql.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Tests.Postgres.Fixtures;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using Testcontainers.PostgreSql;

namespace Eventuous.Tests.Postgres.Subscriptions;

public class SubscriptionFixture<TEventStore, TSubscription, TSubscriptionOptions, TEventHandler>(
        Action<TSubscriptionOptions> configureOptions,
        bool                         autoStart         = true,
        Action<IServiceCollection>?  configureServices = null,
        LogLevel                     logLevel          = LogLevel.Information
    )
    : SubscriptionFixtureBase<PostgreSqlContainer, TSubscription, TSubscriptionOptions, PostgresCheckpointStore, TEventHandler>(autoStart, logLevel)
    where TEventStore : PostgresStore
    where TSubscription : PostgresSubscriptionBase<TSubscriptionOptions>
    where TSubscriptionOptions : PostgresSubscriptionBaseOptions
    where TEventHandler : class, IEventHandler {
    protected internal readonly string SchemaName = GetSchemaName();

    protected virtual string GetConnectionString() => Container.GetConnectionString();

    protected override PostgreSqlContainer CreateContainer() => PostgresContainer.Create();

    protected override PostgresCheckpointStore GetCheckpointStore(IServiceProvider sp) => sp.GetRequiredService<PostgresCheckpointStore>();

    protected override void ConfigureSubscription(TSubscriptionOptions options) {
        options.Schema = SchemaName;
        configureOptions(options);
    }

    protected override void SetupServices(IServiceCollection services) {
        base.SetupServices(services);
        services.AddSingleton(new SchemaInfo(SchemaName));
        services.AddEventuousPostgres(GetConnectionString(), SchemaName, true);
        services.AddEventStore<TEventStore>();
        services.AddSingleton(new TestEventHandlerOptions());
        services.AddPostgresCheckpointStore();
        configureServices?.Invoke(services);
    }

    protected override void GetDependencies(IServiceProvider provider) {
        base.GetDependencies(provider);
        DataSource = provider.GetRequiredService<NpgsqlDataSource>();
    }

    public override async Task<ulong> GetLastPosition() {
        var             query      = $"select m.global_position from {SchemaName}.messages m order by m.global_position desc limit 1";
        await using var connection = await DataSource.OpenConnectionAsync();
        await using var cmd        = new NpgsqlCommand(query, connection);
        await using var reader     = await cmd.ExecuteReaderAsync();
        await reader.ReadAsync();

        return reader.IsDBNull(0) ? 0 : (ulong)reader.GetInt64(0);
    }

    public NpgsqlDataSource DataSource { get; private set; } = null!;
}

public record SchemaInfo(string Schema);
