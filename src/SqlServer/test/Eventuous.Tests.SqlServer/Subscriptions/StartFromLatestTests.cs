// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.SqlServer.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using Testcontainers.MsSql;

namespace Eventuous.Tests.SqlServer.Subscriptions;

[NotInParallel]
public class StartAllFromLatest()
    : StartFromLatestBase<MsSqlContainer, SqlServerAllStreamSubscription, SqlServerAllStreamSubscriptionOptions, SqlServerCheckpointStore>(
        new("latest-stream"),
        new SubscriptionFixture<SqlServerAllStreamSubscription, SqlServerAllStreamSubscriptionOptions, TestEventHandler>(
            opt => opt.StartFrom = InitialPosition.Latest,
            false
        )
    ) {
    [Test]
    public async Task SqlServer_ShouldHandleFirstEventAppendedAfterStart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedAfterStart(cancellationToken);
    }

    [Test]
    public async Task SqlServer_ShouldHandleFirstEventAppendedBeforeReconnect(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeReconnect(cancellationToken);
    }

    [Test]
    public async Task SqlServer_ShouldHandleFirstEventAppendedBeforeRestart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeRestart(cancellationToken);
    }

    [Test]
    public async Task SqlServer_ShouldNotHandleSingleEventAppendedBeforeStart(CancellationToken cancellationToken) {
        await ShouldNotHandleSingleEventAppendedBeforeStart(cancellationToken);
    }
}

[ClassDataSource<StreamNameFixture>(Shared = SharedType.None)]
[NotInParallel]
public class StartStreamFromLatest(StreamNameFixture streamNameFixture)
    : StartFromLatestBase<MsSqlContainer, SqlServerStreamSubscription, SqlServerStreamSubscriptionOptions, SqlServerCheckpointStore>(
        streamNameFixture.StreamName,
        new SubscriptionFixture<SqlServerStreamSubscription, SqlServerStreamSubscriptionOptions, TestEventHandler>(
            opt => {
                opt.Stream    = streamNameFixture.StreamName;
                opt.StartFrom = InitialPosition.Latest;
            },
            false
        )
    ) {
    [Test]
    public async Task SqlServer_ShouldHandleFirstEventAppendedAfterStart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedAfterStart(cancellationToken);
    }

    [Test]
    public async Task SqlServer_ShouldHandleFirstEventAppendedBeforeReconnect(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeReconnect(cancellationToken);
    }

    [Test]
    public async Task SqlServer_ShouldHandleFirstEventAppendedBeforeRestart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeRestart(cancellationToken);
    }

    [Test]
    public async Task SqlServer_ShouldNotHandleSingleEventAppendedBeforeStart(CancellationToken cancellationToken) {
        await ShouldNotHandleSingleEventAppendedBeforeStart(cancellationToken);
    }
}
