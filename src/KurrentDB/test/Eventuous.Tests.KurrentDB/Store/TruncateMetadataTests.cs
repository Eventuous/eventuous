using System.Text;
using System.Text.Json.Nodes;
using Eventuous.KurrentDB;
using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using KurrentDB.Client;

// ReSharper disable UnusedType.Global

namespace Eventuous.Tests.KurrentDB.Store;

[InheritsTests]
[ClassDataSource<StoreFixture>(Shared = SharedType.PerClass)]
public class TruncateMetadataTests(StoreFixture fixture) : TruncateMetadataTestsBase(fixture);

[InheritsTests]
[ClassDataSource<OlderServerStoreFixture>(Shared = SharedType.PerClass)]
public class TruncateMetadataOnOlderServerTests(OlderServerStoreFixture fixture) : TruncateMetadataTestsBase(fixture);

/// <summary>
/// Truncation must only change the truncate position in the stream metadata.
/// </summary>
public abstract class TruncateMetadataTestsBase {
    const int  EventCount  = 5;
    const long AnyVersion  = -2;
    const long LastVersion = EventCount - 1;

    readonly StoreFixture _fixture;

    protected TruncateMetadataTestsBase(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        _fixture = fixture;
    }

    [Test]
    [Category("Store")]
    [Arguments(AnyVersion)]
    [Arguments(LastVersion)]
    public async Task ShouldKeepOtherMetadata(long expectedVersion, CancellationToken cancellationToken) {
        // The client can't read custom values that are objects or arrays, and it loses the precision of large numbers
        const string metadata = """
            {
              "$maxAge": 86400, "$maxCount": 4, "$tb": 1, "$cacheControl": 60,
              "$acl": { "$r": "reader", "$w": ["writer", "$admins"], "$d": [], "$mr": ["$all"] },
              "text": "vær så god", "number": 9007199254740993, "nothing": null, "flag": true,
              "nested": { "$tb": 42, "list": [1, "two", { "three": 3 }] }
            }
            """;
        var stream = await CreateStream();
        await SetMetadata(stream, metadata, cancellationToken);

        await _fixture.EventStore.TruncateStream(stream, new(3), new(expectedVersion), cancellationToken);

        await AssertMetadata(stream, metadata.Replace("\"$tb\": 1,", "\"$tb\": 3,"), cancellationToken);
        await Assert.That(await ReadRevisions(stream, cancellationToken)).IsEquivalentTo([3L, 4L]);
    }

    [Test]
    [Category("Store")]
    [Arguments(AnyVersion)]
    [Arguments(LastVersion)]
    public async Task ShouldKeepConcurrentMetadataChange(long expectedVersion, CancellationToken cancellationToken) {
        var stream = await CreateStream();
        await SetMetadata(stream, """{"$maxCount":4}""", cancellationToken);

        await using var client = CreateClient(new(() => SetMetadata(stream, """{"$maxCount":3,"added":true}""", cancellationToken)));

        await CreateStore(client).TruncateStream(stream, new(1), new(expectedVersion), cancellationToken);

        await AssertMetadata(stream, """{"$maxCount":3,"added":true,"$tb":1}""", cancellationToken);
    }

    [Test]
    [Category("Store")]
    [Arguments(AnyVersion)]
    [Arguments(LastVersion)]
    public async Task ShouldKeepMetadataCreatedConcurrently(long expectedVersion, CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await using var client = CreateClient(new(() => SetMetadata(stream, """{"$maxCount":3}""", cancellationToken)));

        await CreateStore(client).TruncateStream(stream, new(1), new(expectedVersion), cancellationToken);

        await AssertMetadata(stream, """{"$maxCount":3,"$tb":1}""", cancellationToken);
    }

    [Test]
    [Category("Store")]
    [Arguments(AnyVersion)]
    [Arguments(LastVersion)]
    public async Task ShouldFailWhenMetadataKeepsChanging(long expectedVersion, CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await using var client = CreateClient(new(() => SetMetadata(stream, """{"$maxCount":4}""", cancellationToken), int.MaxValue));
        var             store  = CreateStore(client);

        await Assert.That(() => store.TruncateStream(stream, new(1), new(expectedVersion), cancellationToken)).Throws<TruncateStreamException>();

        await AssertMetadata(stream, """{"$maxCount":4}""", cancellationToken);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotRestoreStreamDeletedConcurrently(CancellationToken cancellationToken) {
        var stream = await CreateStream();

        await using var client = CreateClient(new(() => _fixture.EventStore.DeleteStream(stream, new(LastVersion), cancellationToken)));
        var             store  = CreateStore(client);

        await Assert.That(() => store.TruncateStream(stream, new(1), new(LastVersion), cancellationToken)).Throws<StreamNotFound>();

        await Assert.That(await _fixture.EventStore.StreamExists(stream, cancellationToken)).IsFalse();
    }

    KurrentDBClient CreateClient(BeforeMetadataWrite interceptor) {
        var settings = KurrentDBClientSettings.Create(_fixture.Container.GetConnectionString());
        settings.Interceptors = [interceptor];

        // Conflicts must be detected even if the client is configured not to throw
        settings.OperationOptions.ThrowOnAppendFailure = false;

        return new(settings);
    }

    KurrentDBEventStore CreateStore(KurrentDBClient client) => new(client, _fixture.Serializer);

    async Task<StreamName> CreateStream() {
        var stream = Helpers.GetStreamName();
        await _fixture.AppendEvents(stream, [.. _fixture.CreateEvents(EventCount)], ExpectedStreamVersion.NoStream);

        return stream;
    }

    Task SetMetadata(StreamName stream, string metadata, CancellationToken cancellationToken)
        => _fixture.Client.AppendToStreamAsync(
            $"$${stream}",
            StreamState.Any,
            [new(Uuid.NewUuid(), "$metadata", Encoding.UTF8.GetBytes(metadata))],
            cancellationToken: cancellationToken
        );

    async Task AssertMetadata(StreamName stream, string expected, CancellationToken cancellationToken) {
        var events = await _fixture.Client
            .ReadStreamAsync(Direction.Backwards, $"$${stream}", StreamPosition.End, 1, cancellationToken: cancellationToken)
            .ToArrayAsync(cancellationToken);
        var actual = JsonNode.Parse(events[0].Event.Data.Span);

        await Assert.That(JsonNode.DeepEquals(actual, JsonNode.Parse(expected))).IsTrue().Because($"the metadata is {actual}");
    }

    async Task<long[]> ReadRevisions(StreamName stream, CancellationToken cancellationToken)
        => [.. (await _fixture.EventStore.ReadEvents(stream, StreamReadPosition.Start, 100, true, cancellationToken)).Select(x => x.Revision)];
}
