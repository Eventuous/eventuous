using Eventuous.Sqlite;
using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;

namespace Eventuous.Tests.Sqlite.Store;

[ClassDataSource<StoreFixture>]
public class CancellationTests {
    readonly StoreFixture _fixture;

    public CancellationTests(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        _fixture = fixture;
    }

    /// <summary>
    /// The token is cancelled while the first event is deserialized, so the read of the second one gets cancelled
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldPropagateCancellationOfReadInProgress() {
        var stream = Helpers.GetStreamName();
        await _fixture.AppendEvents(stream, [.. _fixture.CreateEvents(3)], ExpectedStreamVersion.NoStream);

        using var cts = new CancellationTokenSource();
        var token = cts.Token;

        var store = new SqliteStore(
            new() { ConnectionString = _fixture.ConnectionString, Schema = _fixture.SchemaName },
            new CancellingSerializer(_fixture.Serializer, cts)
        );

        await Assert.That(() => store.ReadStream(stream, StreamReadPosition.Start, cancellationToken: token)!).Throws<OperationCanceledException>();
    }

    sealed class CancellingSerializer(IEventSerializer inner, CancellationTokenSource cts) : IEventSerializer {
        public DeserializationResult DeserializeEvent(ReadOnlySpan<byte> data, string eventType, string contentType) {
            cts.Cancel();

            return inner.DeserializeEvent(data, eventType, contentType);
        }

        public SerializationResult SerializeEvent(object evt) => inner.SerializeEvent(evt);
    }
}
