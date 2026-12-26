using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;

namespace Eventuous.Tests.Persistence.Base.Store;

public abstract class StoreTruncateTests<T> where T : StoreFixtureBase {
    readonly T _fixture;

    protected StoreTruncateTests(T fixture) {
        _fixture = fixture;
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
    }

    [Test]
    [Category("Store")]
    [Arguments(0, new long[] { 0, 1, 2, 3, 4 })]
    [Arguments(2, new long[] { 2, 3, 4 })]
    [Arguments(4, new long[] { 4 })]
    [Arguments(5, new long[0])]
    [Arguments(100, new long[0])]
    public async Task ShouldDeleteEventsBeforePosition(int position, long[] expected, CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await _fixture.EventStore.TruncateStream(stream, new(position), ExpectedStreamVersion.Any, cancellationToken);

        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo(expected);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldKeepVersionWhenAllEventsAreTruncated(CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await _fixture.EventStore.TruncateStream(stream, new(EventCount), ExpectedStreamVersion.Any, cancellationToken);

        await Assert.That(await _fixture.EventStore.StreamExists(stream, cancellationToken)).IsTrue();

        var result = await _fixture.AppendEvent(stream, Helpers.CreateEvent(), new(EventCount - 1));
        await Assert.That(result.NextExpectedVersion).IsEqualTo(EventCount);
        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([(long)EventCount]);
    }

    [Test]
    [Category("Store")]
    [Arguments(2)]
    [Arguments(5)]
    [Arguments(100)]
    public async Task ShouldNotTruncateOnWrongVersion(int position, CancellationToken cancellationToken) {
        var stream = await CreateStream();

        // The exception type differs between stores
        await Assert.That(() => _fixture.EventStore.TruncateStream(stream, new(position), new(1), cancellationToken)).Throws<Exception>();
        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([0L, 1L, 2L, 3L, 4L]);
    }

    const int EventCount = 5;

    async Task<StreamName> CreateStream() {
        var stream = Helpers.GetStreamName();
        await _fixture.AppendEvents(stream, [.. _fixture.CreateEvents(EventCount)], ExpectedStreamVersion.NoStream);

        return stream;
    }

    async Task<long[]> ReadRevisions(StreamName stream, CancellationToken cancellationToken)
        => [.. (await _fixture.EventStore.ReadEvents(stream, StreamReadPosition.Start, 100, true, cancellationToken)).Select(x => x.Revision)];
}
