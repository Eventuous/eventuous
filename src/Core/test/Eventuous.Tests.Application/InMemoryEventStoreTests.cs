using Eventuous.Testing;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Persistence.Base.Store;

// ReSharper disable UnusedType.Global

namespace Eventuous.Tests.Application;

public sealed class InMemoryStoreFixture : StoreFixtureBase {
    public InMemoryStoreFixture() => EventStore = new InMemoryEventStore();
}

[InheritsTests]
[ClassDataSource<InMemoryStoreFixture>]
public class InMemoryTruncate(InMemoryStoreFixture fixture) : StoreTruncateTests<InMemoryStoreFixture>(fixture);
