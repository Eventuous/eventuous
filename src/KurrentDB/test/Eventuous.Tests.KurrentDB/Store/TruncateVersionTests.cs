using Eventuous.KurrentDB;
using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Persistence.Base.Store;
using Grpc.Core;
using Grpc.Core.Interceptors;
using KurrentDB.Client;

// ReSharper disable UnusedType.Global

namespace Eventuous.Tests.KurrentDB.Store;

[InheritsTests]
[ClassDataSource<OlderServerStoreFixture>(Shared = SharedType.PerClass)]
public class TruncateOnOlderServer(OlderServerStoreFixture fixture) : StoreTruncateTests<OlderServerStoreFixture>(fixture);

[InheritsTests]
[ClassDataSource<OlderServerStoreFixture>(Shared = SharedType.PerClass)]
public class TruncateVersionOnOlderServerTests(OlderServerStoreFixture fixture) : TruncateVersionTestsBase(fixture);

[InheritsTests]
[ClassDataSource<StoreFixture>(Shared = SharedType.PerClass)]
public class TruncateVersionTests(StoreFixture fixture) : TruncateVersionTestsBase(fixture) {
    [Test]
    [Category("Store")]
    public async Task ShouldNotTruncateWhenStreamChangesAfterVersionCheck(CancellationToken cancellationToken) {
        var stream = await CreateStream();

        var settings = KurrentDBClientSettings.Create(Fixture.Container.GetConnectionString());
        settings.Interceptors = [new BeforeAppendRecords(() => Fixture.AppendEvent(stream, Helpers.CreateEvent(), ExpectedStreamVersion.Any))];
        await using var client = new KurrentDBClient(settings);

        var store = new KurrentDBEventStore(client, Fixture.Serializer);

        await Assert.That(() => store.TruncateStream(stream, new(100), new(EventCount - 1), cancellationToken)).Throws<TruncateStreamException>();
        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([0L, 1L, 2L, 3L, 4L, 5L]);
    }

    class BeforeAppendRecords(Func<Task> action) : Interceptor {
        public override AsyncUnaryCall<TResponse> AsyncUnaryCall<TRequest, TResponse>(
                TRequest                                        request,
                ClientInterceptorContext<TRequest, TResponse>   context,
                AsyncUnaryCallContinuation<TRequest, TResponse> continuation
            ) {
            if (context.Method.Name == "AppendRecords") Task.Run(action).GetAwaiter().GetResult();

            return continuation(request, context);
        }
    }
}

/// <summary>
/// The metadata stream has its own revisions, so these tests make sure that the expected version isn't compared with them.
/// </summary>
public abstract class TruncateVersionTestsBase {
    protected const int EventCount = 5;

    protected StoreFixture Fixture { get; }

    protected TruncateVersionTestsBase(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        Fixture = fixture;
    }

    [Test]
    [Category("Store")]
    [Arguments(0)] // Revision of the metadata stream
    [Arguments(1)]
    [Arguments(5)]
    public async Task ShouldNotTruncateOnWrongVersionWhenMetadataExists(int wrongVersion, CancellationToken cancellationToken) {
        var stream = await CreateStream();
        await Fixture.EventStore.TruncateStream(stream, new(1), ExpectedStreamVersion.Any, cancellationToken);
        await Assert.That(await GetMetadataRevision(stream, cancellationToken)).IsEqualTo(0);

        await Assert.That(() => Fixture.EventStore.TruncateStream(stream, new(3), new(wrongVersion), cancellationToken)).Throws<TruncateStreamException>();

        await Assert.That(await GetMetadataRevision(stream, cancellationToken)).IsEqualTo(0);
        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([1L, 2L, 3L, 4L]);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldReportMissingStream(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();

        await Assert.That(() => Fixture.EventStore.TruncateStream(stream, new(1), new(0), cancellationToken)).Throws<StreamNotFound>();
        await Assert.That(await GetMetadataRevision(stream, cancellationToken)).IsNull();
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotHideFutureEventsWhenNoStreamIsExpected(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();

        await Fixture.EventStore.TruncateStream(stream, new(1), ExpectedStreamVersion.NoStream, cancellationToken);
        await Fixture.AppendEvent(stream, Helpers.CreateEvent(), ExpectedStreamVersion.NoStream);

        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([0L]);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotTruncateExistingStreamWhenNoStreamIsExpected(CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await Assert.That(() => Fixture.EventStore.TruncateStream(stream, new(2), ExpectedStreamVersion.NoStream, cancellationToken)).Throws<TruncateStreamException>();
        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([0L, 1L, 2L, 3L, 4L]);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotRestoreDeletedStream(CancellationToken cancellationToken) {
        var stream = await CreateStream();
        await Fixture.EventStore.DeleteStream(stream, new(EventCount - 1), cancellationToken);

        await Assert.That(() => Fixture.EventStore.TruncateStream(stream, new(2), new(EventCount - 1), cancellationToken)).Throws<StreamNotFound>();
        await Assert.That(await Fixture.EventStore.StreamExists(stream, cancellationToken)).IsFalse();
    }

    protected async Task<StreamName> CreateStream() {
        var stream = Helpers.GetStreamName();
        await Fixture.AppendEvents(stream, [.. Fixture.CreateEvents(EventCount)], ExpectedStreamVersion.NoStream);

        return stream;
    }

    protected async Task<long[]> ReadRevisions(StreamName stream, CancellationToken cancellationToken)
        => [.. (await Fixture.EventStore.ReadEvents(stream, StreamReadPosition.Start, 100, true, cancellationToken)).Select(x => x.Revision)];

    async Task<long?> GetMetadataRevision(StreamName stream, CancellationToken cancellationToken)
        => (await Fixture.Client.GetStreamMetadataAsync(stream, cancellationToken: cancellationToken)).MetastreamRevision?.ToInt64();
}
