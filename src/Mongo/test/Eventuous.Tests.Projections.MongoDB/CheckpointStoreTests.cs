// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Projections.MongoDB;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Tests.Projections.MongoDB.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Eventuous.Tests.Projections.MongoDB;

[ClassDataSource<IntegrationFixture>(Shared = SharedType.PerTestSession)]
public class CheckpointStoreTests(IntegrationFixture fixture) {
    [Test]
    public async Task ShouldReturnEmptyWhenNothingIsStored(CancellationToken cancellationToken) {
        var loaded = await CreateStore().GetLastCheckpoint(_id, cancellationToken);

        await Assert.That(loaded.IsEmpty).IsTrue();
    }

    [Test]
    public async Task ShouldStoreStartOfStreamAndThenPosition(CancellationToken cancellationToken) {
        await StoreAndCheck(Checkpoint.StartOfStream(_id));
        await StoreAndCheck(new(_id, 0));
        await StoreAndCheck(new(_id, 42));

        return;

        async Task StoreAndCheck(Checkpoint checkpoint) {
            var store = CreateStore();
            await store.GetLastCheckpoint(_id, cancellationToken);
            await store.StoreCheckpoint(checkpoint, true, cancellationToken);

            // Another instance, so nothing can come from memory
            await Assert.That(await CreateStore().GetLastCheckpoint(_id, cancellationToken)).IsEqualTo(checkpoint);
        }
    }

    [Test]
    public async Task ShouldStoreBatchedCheckpointWithoutLoadingFirst(CancellationToken cancellationToken) {
        await using var store = CreateStore(new());
        await store.StoreCheckpoint(new(_id, 1), false, cancellationToken);

        await WaitForPosition(1, cancellationToken);
    }

    [Test]
    public async Task ShouldNotReplaceForcedCheckpointWithBatchedOneReceivedBefore(CancellationToken cancellationToken) {
        await using var store = CreateStore(new() { BatchSize = 10, BatchIntervalSec = 1 });
        await store.GetLastCheckpoint(_id, cancellationToken);
        await store.StoreCheckpoint(new(_id, 1), false, cancellationToken);

        // The subscription stops, which stores the last position, and starts again
        await store.StoreCheckpoint(new(_id, 2), true, cancellationToken);
        await store.GetLastCheckpoint(_id, cancellationToken);

        // Wait until the batch interval is over
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken);

        await Assert.That(await ReadPosition(cancellationToken)).IsEqualTo(2ul);
    }

    [Test]
    public async Task ShouldNotDropBatchWhenLoadedAgain(CancellationToken cancellationToken) {
        await using var store = CreateStore(new() { BatchSize = 2, BatchIntervalSec = 0 });
        await store.GetLastCheckpoint(_id, cancellationToken);
        await store.StoreCheckpoint(new(_id, 1), false, cancellationToken);
        await store.GetLastCheckpoint(_id, cancellationToken);
        await store.StoreCheckpoint(new(_id, 2), false, cancellationToken);

        await WaitForPosition(2, cancellationToken);
    }

    [Test]
    public async Task ShouldKeepStoringAfterFailure(CancellationToken cancellationToken) {
        var options = new MongoCheckpointStoreOptions { CollectionName = $"checkpoint-{_id}" };

        // The database rejects position 1
        await fixture.Mongo.CreateCollectionAsync(
            options.CollectionName,
            new CreateCollectionOptions<BsonDocument> { Validator = new BsonDocument("Position", new BsonDocument("$ne", 1)) },
            cancellationToken
        );

        await using var store = CreateStore(options);
        await store.GetLastCheckpoint(_id, cancellationToken);
        await store.StoreCheckpoint(new(_id, 1), false, cancellationToken);
        await store.StoreCheckpoint(new(_id, 2), false, cancellationToken);

        await WaitForPosition(2, cancellationToken, options.CollectionName);
    }

    [Test]
    public async Task ShouldStoreWhatIsBatchedWhenDisposed(CancellationToken cancellationToken) {
        var store = CreateStore(new() { BatchSize = 10, BatchIntervalSec = 60 });
        await store.StoreCheckpoint(new(_id, 1), false, cancellationToken);
        await store.StoreCheckpoint(new(_id, 2), false, cancellationToken);
        await store.DisposeAsync();

        await Assert.That(await ReadPosition(cancellationToken)).IsEqualTo(2ul);
    }

    readonly string _id = Guid.NewGuid().ToString("N");

    MongoCheckpointStore CreateStore() => new(fixture.Mongo, NullLoggerFactory.Instance);

    MongoCheckpointStore CreateStore(MongoCheckpointStoreOptions options) => new(fixture.Mongo, options, NullLoggerFactory.Instance);

    async Task WaitForPosition(ulong position, CancellationToken cancellationToken, string collectionName = "checkpoint") {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(10));

        while (await ReadPosition(cts.Token, collectionName) != position) {
            await Task.Delay(50, cts.Token);
        }
    }

    async Task<ulong?> ReadPosition(CancellationToken cancellationToken, string collectionName = "checkpoint") {
        var stored = await fixture.Mongo.GetCollection<BsonDocument>(collectionName)
            .Find(new BsonDocument("_id", _id))
            .SingleOrDefaultAsync(cancellationToken);

        return (ulong?)stored?["Position"].ToInt64();
    }
}
