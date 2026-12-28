using Eventuous.Sqlite;
using Eventuous.Tests.Sqlite.Fixtures;
using Microsoft.Extensions.DependencyInjection;

namespace Eventuous.Tests.Sqlite.Store;

public sealed class StoreFixture : SqliteStoreFixtureBase {
    public string SchemaName { get; } = GetSchemaName();

    protected override void SetupServices(IServiceCollection services) {
        services.AddEventuousSqlite(ConnectionString, SchemaName, true);
        services.AddEventStore<SqliteStore>();
    }
}
