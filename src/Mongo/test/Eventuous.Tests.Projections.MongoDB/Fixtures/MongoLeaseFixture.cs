using MongoDB.Driver;
using MongoDefaults = Eventuous.Projections.MongoDB.Tools.MongoDefaults;
using Testcontainers.MongoDb;
using TUnit.Core.Interfaces;

namespace Eventuous.Tests.Projections.MongoDB.Fixtures;

public sealed class MongoLeaseFixture : IAsyncInitializer, IAsyncDisposable {
    public IMongoDatabase Mongo { get; private set; } = null!;

    MongoDbContainer _container = null!;

    public async Task InitializeAsync() {
        // Conventions only apply to class maps created afterwards, so register before any lease serializer is used.
        MongoDefaults.RegisterConventions();

        _container = new MongoDbBuilder().WithImage("mongo:8").Build();
        await _container.StartAsync();
        var settings = MongoClientSettings.FromConnectionString(_container.GetConnectionString());
        Mongo = new MongoClient(settings).GetDatabase("leases-test");
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();
}
