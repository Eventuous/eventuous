// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions;

using Diagnostics;

public delegate void OnSubscribed(string subscriptionId);

public delegate void OnDropped(string subscriptionId, DropReason dropReason, Exception? exception);

public delegate void OnUnsubscribed(string subscriptionId);

public interface IMessageSubscription {
    string SubscriptionId { get; }

    /// <summary>
    /// Whether the subscription is currently running. Stays true across internal reconnects; flips to
    /// false only when the supervisor loop exits (a terminal failure or an explicit Unsubscribe).
    /// </summary>
    bool IsRunning { get; }

    /// <summary>
    /// Maximum consecutive transient failures before the subscription gives up and stops.
    /// Zero means unlimited retries. Set before <see cref="Subscribe"/> to take effect.
    /// Grouped subscriptions receive the group default during options configuration, which their own configuration can override.
    /// </summary>
    int MaxConsecutiveFailures { get; set; }

    /// <summary>
    /// Starts the subscription, returning once it is up. One run per instance — calling it again before
    /// <see cref="Unsubscribe"/> completes throws <see cref="InvalidOperationException"/>. A subscription
    /// that failed to come up isn't running, so it can be started again.
    /// </summary>
    /// <param name="onSubscribed">Called each time the subscription comes up, including after a resubscribe.</param>
    /// <param name="onDropped">Called each time it goes down.</param>
    /// <param name="cancellationToken">Cancelling it stops the subscription.</param>
    ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken);

    ValueTask Unsubscribe(OnUnsubscribed onUnsubscribed, CancellationToken cancellationToken);
}

public interface IMeasuredSubscription {
    GetSubscriptionEndOfStream GetMeasure();

    /// <summary>
    /// Identifies the source read by <see cref="GetMeasure"/>. Equal keys share one end-of-stream
    /// read per metric collection. Include the store/client, schema and stream (and any other
    /// setting that changes the result). Keys must be immutable and must not contain subscription IDs.
    /// Null keeps independent reads for existing implementations. Keys are never exported as tags.
    /// </summary>
    object? EndOfStreamSourceKey => null;
}
