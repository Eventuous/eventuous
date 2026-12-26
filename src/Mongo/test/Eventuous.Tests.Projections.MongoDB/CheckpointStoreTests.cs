// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Projections.MongoDB;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Tests.Projections.MongoDB.Fixtures;
using Microsoft.Extensions.Logging.Abstractions;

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

    readonly string _id = Guid.NewGuid().ToString("N");

    MongoCheckpointStore CreateStore() => new(fixture.Mongo, NullLoggerFactory.Instance);
}
