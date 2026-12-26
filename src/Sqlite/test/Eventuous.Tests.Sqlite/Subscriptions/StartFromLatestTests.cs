// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sqlite.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Subscriptions.Base;

namespace Eventuous.Tests.Sqlite.Subscriptions;

[InheritsTests]
[NotInParallel]
public class StartAllFromLatest() : SqliteStartFromLatestBase<SqliteAllStreamSubscription, SqliteAllStreamSubscriptionOptions>(
    new(
        opt => opt.StartFrom = InitialPosition.Latest,
        false
    )
);

[InheritsTests]
[NotInParallel]
public class StartStreamFromLatest() : SqliteStartFromLatestBase<SqliteStreamSubscription, SqliteStreamSubscriptionOptions>(
    new(
        opt => {
            opt.Stream    = StreamName;
            opt.StartFrom = InitialPosition.Latest;
        },
        false
    )
);

/// <summary>
/// SQLite counterpart of <see cref="StartFromLatestBase{TContainer,TSubscription,TSubscriptionOptions,TCheckpointStore}"/>,
/// written against the standalone SQLite fixture since it isn't container-backed.
/// </summary>
public abstract class SqliteStartFromLatestBase<TSubscription, TSubscriptionOptions>(
        SubscriptionFixture<TSubscription, TSubscriptionOptions, TestEventHandler> fixture
    ) : SubscriptionTestBase(fixture)
    where TSubscription : SqliteSubscriptionBase<TSubscriptionOptions>
    where TSubscriptionOptions : SqliteSubscriptionBaseOptions {
    protected static readonly StreamName StreamName = new("latest-stream");

    /// <summary>
    /// The first position can be zero, so an empty store must not be confused with a store that has one event.
    /// </summary>
    [Test]
    public async Task Sqlite_ShouldHandleFirstEventAppendedAfterStart(CancellationToken cancellationToken) {
        await fixture.StartSubscription();
        var evt = await Append(ExpectedStreamVersion.NoStream);

        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
    }

    /// <summary>
    /// The subscription started when the store was empty, so an event appended before it reconnects is new to it.
    /// </summary>
    [Test]
    public async Task Sqlite_ShouldHandleFirstEventAppendedBeforeReconnect(CancellationToken cancellationToken) {
        await fixture.StartSubscription();
        await fixture.StopSubscription();
        var evt = await Append(ExpectedStreamVersion.NoStream);

        await fixture.StartSubscription();
        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
    }

    /// <summary>
    /// A new subscription instance has only the checkpoint store to tell that the subscription started on an empty store.
    /// </summary>
    [Test]
    public async Task Sqlite_ShouldHandleFirstEventAppendedBeforeRestart(CancellationToken cancellationToken) {
        await fixture.StartSubscription();
        await fixture.StopSubscription();
        var evt = await Append(ExpectedStreamVersion.NoStream);

        await fixture.ReplaceSubscription();
        await fixture.StartSubscription();
        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
    }

    [Test]
    public async Task Sqlite_ShouldNotHandleSingleEventAppendedBeforeStart(CancellationToken cancellationToken) {
        await Append(ExpectedStreamVersion.NoStream);
        await fixture.StartSubscription();
        var evt = await Append(new(0));

        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
        await Assert.That(fixture.Handler.Count).IsEqualTo(1);
    }

    async Task<object> Append(ExpectedStreamVersion expectedVersion) {
        var evt = Helpers.CreateEvent();
        await fixture.EventStore.AppendEvents(StreamName, expectedVersion, [new NewStreamEvent(Guid.NewGuid(), evt, new())], default);

        return evt;
    }
}
