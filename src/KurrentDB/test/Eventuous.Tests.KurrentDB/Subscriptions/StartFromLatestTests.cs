// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.KurrentDB.Subscriptions;
using Eventuous.Subscriptions.Filters;
using Eventuous.Sut.Domain;
using Eventuous.Tests.KurrentDB.Subscriptions.Fixtures;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Subscriptions.Base;
using Testcontainers.KurrentDb;

namespace Eventuous.Tests.KurrentDB.Subscriptions;

[ClassDataSource<StreamNameFixture>(Shared = SharedType.None)]
[NotInParallel]
public class StartStreamFromLatest(StreamNameFixture streamNameFixture)
    : StartFromLatestBase<KurrentDbContainer, StreamSubscription, StreamSubscriptionOptions, TestCheckpointStore>(
        streamNameFixture.StreamName,
        new CatchUpSubscriptionFixture<StreamSubscription, StreamSubscriptionOptions, TestEventHandler>(
            opt => {
                opt.StreamName = streamNameFixture.StreamName;
                opt.StartFrom  = InitialPosition.Latest;
            },
            streamNameFixture.StreamName,
            false
        )
    ) {
    [Test]
    public async Task Esdb_ShouldHandleFirstEventAppendedAfterStart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedAfterStart(cancellationToken);
    }

    [Test]
    public async Task Esdb_ShouldHandleFirstEventAppendedBeforeRestart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeRestart(cancellationToken);
    }

    [Test]
    public async Task Esdb_ShouldHandleEventAppendedToExistingStreamBeforeRestart(CancellationToken cancellationToken) {
        await ShouldHandleEventAppendedToExistingStreamBeforeRestart(cancellationToken);
    }

    [Test]
    public async Task Esdb_ShouldNotHandleSingleEventAppendedBeforeStart(CancellationToken cancellationToken) {
        await ShouldNotHandleSingleEventAppendedBeforeStart(cancellationToken);
    }
}

/// <summary>
/// Custom checkpoint stores are allowed to ignore a checkpoint without a position, so the subscription must remember
/// that it started on an empty stream for as long as it lives.
/// </summary>
[ClassDataSource<StoreFixture>(Shared = SharedType.None)]
[NotInParallel]
public class StartStreamFromLatestWithBasicCheckpointStore(StoreFixture fixture) {
    [Before(Test)]
    public void RegisterTypes() => fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);

    [Test]
    public async Task Esdb_ShouldHandleFirstEventAppendedBeforeReconnect(CancellationToken cancellationToken) {
        var stream  = new StreamName($"test-{Guid.NewGuid():N}");
        var handler = new TestEventHandler();

        await using var subscription = new StreamSubscription(
            fixture.Client,
            new() {
                StreamName     = stream,
                SubscriptionId = $"test-{Guid.NewGuid():N}",
                StartFrom      = InitialPosition.Latest
            },
            new PositionOnlyCheckpointStore(),
            new ConsumePipe().AddDefaultConsumer(handler),
            eventSerializer: fixture.Serializer
        );

        await subscription.Subscribe(_ => { }, (_, _, _) => { }, cancellationToken);
        await subscription.Unsubscribe(_ => { }, cancellationToken);

        var evt = Helpers.CreateEvent();
        await fixture.AppendEvent(stream, evt, ExpectedStreamVersion.NoStream);

        await subscription.Subscribe(_ => { }, (_, _, _) => { }, cancellationToken);
        await handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await subscription.Unsubscribe(_ => { }, cancellationToken);
    }

    class PositionOnlyCheckpointStore : ICheckpointStore {
        ulong? _position;

        public ValueTask<Checkpoint> GetLastCheckpoint(string checkpointId, CancellationToken cancellationToken)
            => new(new Checkpoint(checkpointId, _position));

        public ValueTask<Checkpoint> StoreCheckpoint(Checkpoint checkpoint, bool force, CancellationToken cancellationToken) {
            _position = checkpoint.Position ?? _position;

            return new(checkpoint);
        }
    }
}
