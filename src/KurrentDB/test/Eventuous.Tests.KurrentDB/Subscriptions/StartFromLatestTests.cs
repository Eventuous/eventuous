// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.KurrentDB.Subscriptions;
using Eventuous.Tests.KurrentDB.Subscriptions.Fixtures;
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
