using Eventuous.Sqlite;
using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Microsoft.Data.Sqlite;

namespace Eventuous.Tests.Sqlite.Store;

[ClassDataSource<StoreFixture>]
public class ExpectedVersionTests {
    readonly StoreFixture _fixture;

    public ExpectedVersionTests(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        _fixture = fixture;
    }

    IEventStore Store => _fixture.EventStore;

    [Test]
    [Category("Store")]
    [Arguments(-1)]
    [Arguments(1)]
    public async Task ShouldRejectEmptyAppendOnWrongVersion(int expected, CancellationToken cancellationToken) {
        var stream = await CreateStream(1);

        await Assert.That(() => Store.AppendEvents(stream, new(expected), [], cancellationToken)!).Throws<OptimisticConcurrencyException>();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldReturnCurrentVersionOnEmptyAppend(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();
        var last   = await _fixture.AppendEvents(stream, [.. _fixture.CreateEvents(3)], ExpectedStreamVersion.NoStream);

        await Assert.That(await Store.AppendEvents(stream, new(2), [], cancellationToken)).IsEqualTo(last);
        await Assert.That(await Store.AppendEvents(stream, ExpectedStreamVersion.Any, [], cancellationToken)).IsEqualTo(last);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotCreateStreamOnEmptyAppend(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();

        await Assert.That(await Store.AppendEvents(stream, ExpectedStreamVersion.NoStream, [], cancellationToken)).IsEqualTo(AppendEventsResult.NoOp);
        await Assert.That(await Store.StreamExists(stream, cancellationToken)).IsFalse();
        await Assert.That(() => Store.AppendEvents(stream, new(0), [], cancellationToken)!).Throws<OptimisticConcurrencyException>();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldRejectAllAppendsWhenEmptyOneHasWrongVersion(CancellationToken cancellationToken) {
        var written = await CreateStream(1);
        var verified = await CreateStream(2);

        await Assert.That(() => _fixture.AppendEventsToMultipleStreams([
                    new(written, new(0), [NewEvent()]),
                    new(verified, new(0), [])
                ]
            )!
        ).Throws<OptimisticConcurrencyException>();

        await Assert.That(await Count(written, cancellationToken)).IsEqualTo(1);

        var results = await _fixture.AppendEventsToMultipleStreams([new(written, new(0), [NewEvent()]), new(verified, new(1), [])]);
        await Assert.That(results.Select(x => x.NextExpectedVersion)).IsEquivalentTo([1L, 1L]);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotReportDuplicateEventIdAsVersionConflict(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();
        var evt    = NewEvent();
        await Store.AppendEvents(stream, ExpectedStreamVersion.NoStream, [evt], cancellationToken);

        await Assert.That(() => Store.AppendEvents(stream, new(0), [evt], cancellationToken)!).Throws<SqliteException>();
        await Assert.That(() => _fixture.AppendEventsToMultipleStreams([new(stream, new(0), [evt])])!).Throws<SqliteException>();
        await Assert.That(await Count(stream, cancellationToken)).IsEqualTo(1);
    }

    /// <summary>
    /// Appends are serialised, so a position can only be taken when the stored version is behind the events
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldReportTakenPositionAsConflict(CancellationToken cancellationToken) {
        var stream = await CreateStream(2);

        await using (var connection = new SqliteConnection(_fixture.ConnectionString)) {
            await connection.OpenAsync(cancellationToken);
            await using var cmd = connection.CreateCommand();
            cmd.CommandText = $"UPDATE {new Schema(_fixture.SchemaName).StreamsTable} SET version = 0 WHERE stream_name = @name";
            cmd.Parameters.AddWithValue("@name", stream.ToString());
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }

        await Assert.That(() => Store.AppendEvents(stream, new(0), [NewEvent()], cancellationToken)!).Throws<OptimisticConcurrencyException>();
    }

    [Test]
    [Category("Store")]
    [Arguments(-1)]
    [Arguments(1)]
    [Arguments(5)]
    public async Task ShouldNotTruncateOnWrongVersion(int expected, CancellationToken cancellationToken) {
        var stream = await CreateStream(3);

        await Assert.That(() => Store.TruncateStream(stream, new(2), new(expected), cancellationToken)).Throws<OptimisticConcurrencyException>();
        await Assert.That(await Count(stream, cancellationToken)).IsEqualTo(3);
    }

    [Test]
    [Category("Store")]
    [Arguments(-2)]
    [Arguments(2)]
    public async Task ShouldTruncateOnExpectedVersion(int expected, CancellationToken cancellationToken) {
        var stream = await CreateStream(3);

        await Store.TruncateStream(stream, new(2), new(expected), cancellationToken);

        var left = await Store.ReadEvents(stream, StreamReadPosition.Start, 10, true, cancellationToken);
        await Assert.That(left.Select(x => x.Revision)).IsEquivalentTo([2L]);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldReportMissingStreamOnTruncate(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();

        await Assert.That(() => Store.TruncateStream(stream, new(1), new(0), cancellationToken)).Throws<StreamNotFound>();
        await Store.TruncateStream(stream, new(1), ExpectedStreamVersion.Any, cancellationToken);
    }

    static NewStreamEvent NewEvent() => new(Guid.NewGuid(), Helpers.CreateEvent(), new());

    async Task<StreamName> CreateStream(int events) {
        var stream = Helpers.GetStreamName();
        await _fixture.AppendEvents(stream, [.. _fixture.CreateEvents(events)], ExpectedStreamVersion.NoStream);

        return stream;
    }

    async Task<int> Count(StreamName stream, CancellationToken cancellationToken)
        => (await Store.ReadEvents(stream, StreamReadPosition.Start, 100, true, cancellationToken)).Length;
}
