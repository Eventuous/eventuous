// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Postgresql;
using Eventuous.Postgresql.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using Testcontainers.PostgreSql;

namespace Eventuous.Tests.Postgres.Subscriptions;

[NotInParallel]
public class StartAllFromLatest()
    : StartFromLatestBase<PostgreSqlContainer, PostgresAllStreamSubscription, PostgresAllStreamSubscriptionOptions, PostgresCheckpointStore>(
        new("latest-stream"),
        new SubscriptionFixture<PostgresStore, PostgresAllStreamSubscription, PostgresAllStreamSubscriptionOptions, TestEventHandler>(
            opt => opt.StartFrom = InitialPosition.Latest,
            false
        )
    ) {
    [Test]
    public async Task Postgres_ShouldHandleFirstEventAppendedAfterStart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedAfterStart(cancellationToken);
    }

    [Test]
    public async Task Postgres_ShouldHandleFirstEventAppendedBeforeReconnect(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeReconnect(cancellationToken);
    }

    [Test]
    public async Task Postgres_ShouldHandleFirstEventAppendedBeforeRestart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeRestart(cancellationToken);
    }

    [Test]
    public async Task Postgres_ShouldNotHandleSingleEventAppendedBeforeStart(CancellationToken cancellationToken) {
        await ShouldNotHandleSingleEventAppendedBeforeStart(cancellationToken);
    }
}

[ClassDataSource<StreamNameFixture>(Shared = SharedType.None)]
[NotInParallel]
public class StartStreamFromLatest(StreamNameFixture streamNameFixture)
    : StartFromLatestBase<PostgreSqlContainer, PostgresStreamSubscription, PostgresStreamSubscriptionOptions, PostgresCheckpointStore>(
        streamNameFixture.StreamName,
        new SubscriptionFixture<PostgresStore, PostgresStreamSubscription, PostgresStreamSubscriptionOptions, TestEventHandler>(
            opt => {
                opt.Stream    = streamNameFixture.StreamName;
                opt.StartFrom = InitialPosition.Latest;
            },
            false
        )
    ) {
    [Test]
    public async Task Postgres_ShouldHandleFirstEventAppendedAfterStart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedAfterStart(cancellationToken);
    }

    [Test]
    public async Task Postgres_ShouldHandleFirstEventAppendedBeforeReconnect(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeReconnect(cancellationToken);
    }

    [Test]
    public async Task Postgres_ShouldHandleFirstEventAppendedBeforeRestart(CancellationToken cancellationToken) {
        await ShouldHandleFirstEventAppendedBeforeRestart(cancellationToken);
    }

    [Test]
    public async Task Postgres_ShouldNotHandleSingleEventAppendedBeforeStart(CancellationToken cancellationToken) {
        await ShouldNotHandleSingleEventAppendedBeforeStart(cancellationToken);
    }
}
