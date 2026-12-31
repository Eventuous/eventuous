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

public class InMemoryEventStoreTests {
    static readonly StreamName Stream = new("test-1");

    readonly InMemoryEventStore _store = new();

    [Before(Test)]
    public Task Seed(CancellationToken cancellationToken) => _store.AppendEvents(Stream, ExpectedStreamVersion.NoStream, [NewEvent()], cancellationToken);

    [Test]
    public async Task ShouldReportConflictOnAppend(CancellationToken cancellationToken) {
        var exception = await Assert.That(() => _store.AppendEvents(Stream, new(3), [NewEvent()], cancellationToken)!).Throws<OptimisticConcurrencyException>();

        await Assert.That(exception!.Message).Contains("Expected 3, actual 0");
    }

    [Test]
    public async Task ShouldReportConflictOnTruncate(CancellationToken cancellationToken)
        => await Assert.That(() => _store.TruncateStream(Stream, new(0), new(3), cancellationToken)).Throws<OptimisticConcurrencyException>();

    [Test]
    public async Task ShouldRejectTruncateAfterFailedFirstAppend(CancellationToken cancellationToken) {
        var stream = new StreamName("test-2");

        await Assert.That(() => _store.AppendEvents(stream, new(0), [NewEvent()], cancellationToken)).Throws<OptimisticConcurrencyException>();
        await Assert.That(() => _store.TruncateStream(stream, new(1), ExpectedStreamVersion.Any, cancellationToken)).Throws<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task ShouldIgnoreTruncateOfMissingStreamWithAny(CancellationToken cancellationToken) {
        var stream = new StreamName("test-missing");

        await _store.TruncateStream(stream, new(1), ExpectedStreamVersion.Any, cancellationToken);
        await Assert.That(await _store.StreamExists(stream, cancellationToken)).IsFalse();
    }

    [Test]
    public async Task ShouldReportConflictOnDelete(CancellationToken cancellationToken)
        => await Assert.That(() => _store.DeleteStream(Stream, new(3), cancellationToken)).Throws<OptimisticConcurrencyException>();

    static NewStreamEvent NewEvent() => new(Guid.NewGuid(), new object(), new());
}
