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
    public async Task ShouldDeleteEventsBeforePosition(int position, long[] expected, CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await _fixture.EventStore.TruncateStream(stream, new(position), ExpectedStreamVersion.Any, cancellationToken);

        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo(expected);
    }

    [Test]
    [Category("Store")]
    [Arguments(6L)]
    [Arguments(100L)]
    [Arguments(2147483648L)]
    public async Task ShouldRejectPositionAfterLastEvent(long position, CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await Assert.That(() => _fixture.EventStore.TruncateStream(stream, new(position), ExpectedStreamVersion.Any, cancellationToken))
            .Throws<ArgumentOutOfRangeException>();

        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([0L, 1L, 2L, 3L, 4L]);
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

        await Assert.That(() => _fixture.EventStore.TruncateStream(stream, new(position), new(1), cancellationToken)).Throws<OptimisticConcurrencyException>();
        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([0L, 1L, 2L, 3L, 4L]);
    }

    [Test]
    [Category("Store")]
    [Arguments(2, new long[] { 2, 3, 4 })]
    [Arguments(5, new long[0])]
    public async Task ShouldTruncateOnCorrectVersion(int position, long[] expected, CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await _fixture.EventStore.TruncateStream(stream, new(position), new(EventCount - 1), cancellationToken);

        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo(expected);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldTruncateAgainOnCorrectVersion(CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await _fixture.EventStore.TruncateStream(stream, new(2), new(EventCount - 1), cancellationToken);
        await _fixture.EventStore.TruncateStream(stream, new(4), new(EventCount - 1), cancellationToken);

        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([4L]);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldCheckVersionWhenAllEventsAreTruncated(CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await _fixture.EventStore.TruncateStream(stream, new(EventCount), ExpectedStreamVersion.Any, cancellationToken);
        await _fixture.EventStore.TruncateStream(stream, new(EventCount), new(EventCount - 1), cancellationToken);

        await Assert.That(() => _fixture.EventStore.TruncateStream(stream, new(EventCount), new(1), cancellationToken)).Throws<OptimisticConcurrencyException>();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldReportMissingStreamOnTruncate(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();

        await Assert.That(() => _fixture.EventStore.TruncateStream(stream, new(1), new(0), cancellationToken)).Throws<StreamNotFound>();
        await Assert.That(await _fixture.EventStore.StreamExists(stream, cancellationToken)).IsFalse();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldReadTruncatedStreamBackwards(CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await _fixture.EventStore.TruncateStream(stream, new(2), ExpectedStreamVersion.Any, cancellationToken);

        var remaining = await _fixture.EventStore.ReadEventsBackwards(stream, StreamReadPosition.End, 100, true, cancellationToken);
        var truncated = await _fixture.EventStore.ReadEventsBackwards(stream, new(1), 100, true, cancellationToken);

        await Assert.That(remaining.Select(x => x.Revision).SequenceEqual([4, 3, 2])).IsTrue();
        await Assert.That(truncated).IsEmpty();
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
