// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using DotNet.Testcontainers.Containers;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Tests.Persistence.Base.Fixtures;

namespace Eventuous.Tests.Subscriptions.Base;

/// <summary>
/// Base test for subscriptions that use <see cref="InitialPosition.Latest"/> when the store has no events, or just one.
/// </summary>
public abstract class StartFromLatestBase<TContainer, TSubscription, TSubscriptionOptions, TCheckpointStore>(
        StreamName streamName,
        SubscriptionFixtureBase<TContainer, TSubscription, TSubscriptionOptions, TCheckpointStore, TestEventHandler> fixture
    ) : SubscriptionTestBase(fixture)
    where TContainer : DockerContainer
    where TSubscription : EventSubscription<TSubscriptionOptions>
    where TSubscriptionOptions : SubscriptionOptions
    where TCheckpointStore : class, ICheckpointStore {
    /// <summary>
    /// The first position can be zero, so an empty store must not be confused with a store that has one event.
    /// </summary>
    protected async Task ShouldHandleFirstEventAppendedAfterStart(CancellationToken cancellationToken) {
        await fixture.StartSubscription();
        var evt = await Append(ExpectedStreamVersion.NoStream);

        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
    }

    /// <summary>
    /// The subscription started when the store was empty, so an event appended before it reconnects is new to it.
    /// </summary>
    protected async Task ShouldHandleFirstEventAppendedBeforeReconnect(CancellationToken cancellationToken) {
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
    protected async Task ShouldHandleFirstEventAppendedBeforeRestart(CancellationToken cancellationToken) {
        await fixture.StartSubscription();
        await fixture.StopSubscription();
        var evt = await Append(ExpectedStreamVersion.NoStream);

        await fixture.ReplaceSubscription();
        await fixture.StartSubscription();
        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
    }

    protected async Task ShouldNotHandleSingleEventAppendedBeforeStart(CancellationToken cancellationToken) {
        await Append(ExpectedStreamVersion.NoStream);
        await fixture.StartSubscription();
        var evt = await Append(new(0));

        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
        await Assert.That(fixture.Handler.Count).IsEqualTo(1);
    }

    /// <summary>
    /// The position the subscription started from must survive a restart, even if it never handled an event.
    /// </summary>
    protected async Task ShouldHandleEventAppendedToExistingStreamBeforeRestart(CancellationToken cancellationToken) {
        await Append(ExpectedStreamVersion.NoStream);
        await fixture.StartSubscription();
        await fixture.StopSubscription();
        var evt = await Append(new(0));

        await fixture.ReplaceSubscription();
        await fixture.StartSubscription();
        await fixture.Handler.AssertCollection(TimeSpan.FromSeconds(2), [evt]).Validate(cancellationToken);
        await fixture.StopSubscription();
        await Assert.That(fixture.Handler.Count).IsEqualTo(1);
    }

    async Task<object> Append(ExpectedStreamVersion expectedVersion) {
        var evt = Helpers.CreateEvent();
        await fixture.AppendEvent(streamName, evt, expectedVersion);

        return evt;
    }
}
