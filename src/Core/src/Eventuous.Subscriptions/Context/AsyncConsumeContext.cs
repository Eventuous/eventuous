// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.Context;

using Logging;

/// <summary>
/// Function to acknowledge the message to the transport
/// </summary>
public delegate ValueTask Acknowledge(IMessageConsumeContext ctx);

/// <summary>
/// Function to report a processing failure to the transport
/// </summary>
public delegate ValueTask Fail(IMessageConsumeContext ctx, Exception exception);

/// <summary>
/// Context type that allows to decouple subscriptions from the actual message processing
/// </summary>
public class AsyncConsumeContext : WrappedConsumeContext {
    readonly Acknowledge _acknowledge;
    readonly Fail        _fail;

    /// <summary>
    /// Creates a new delayed ACK context instance
    /// </summary>
    /// <param name="inner">The original message context</param>
    /// <param name="acknowledge">Function to ACK the message</param>
    /// <param name="fail">Function to NACK the message in case of failure</param>
    public AsyncConsumeContext(IMessageConsumeContext inner, Acknowledge acknowledge, Fail fail) : base(inner) {
        // ReSharper disable once NullCoalescingConditionIsAlwaysNotNullAccordingToAPIContract
        inner.LogContext ??= Logger.Current;
        _acknowledge     =   acknowledge;
        _fail            =   fail;
    }

    /// <summary>
    /// The run that received the message. When it's set, a message that is still waiting for its handler when the run ends
    /// isn't handled, acknowledged or failed. Whether it's delivered again is up to the transport.
    /// </summary>
    public SubscriptionRun? Run { private get; init; }

    /// <summary>
    /// A failed run only cancels its token when it's being stopped, so both are checked. The token of the message isn't, as
    /// it can be cancelled while the run is live, and then nothing would deliver the message again.
    /// </summary>
    internal bool RunIsOver => Run is { } run && (run.Ended.IsCompleted || run.Token.IsCancellationRequested);

    /// <summary>
    /// Acknowledges that the message has been processed successfully. It also gets called if the message was ignored.
    /// </summary>
    /// <returns></returns>
    public ValueTask Acknowledge() => _acknowledge(this);

    /// <summary>
    /// Reports a message processing failure (NACK)
    /// </summary>
    /// <param name="exception">Exception that occurred during message processing</param>
    /// <returns></returns>
    public ValueTask Fail(Exception exception) => _fail(this, exception);

    // Several async filters can queue the same message, such as the default one and a partition, and their workers finish in
    // any order. The message is settled once: by the first worker that knows about a failure, or by the last one.
    int           _workers;
    int           _lastTicket;
    int           _settled;
    LinkedSource? _linkedSources;

    /// <returns>True for the first caller only, which decides what happens to the message.</returns>
    internal bool TrySettle() => Interlocked.Exchange(ref _settled, 1) == 0;

    /// <returns>Ticket of the worker</returns>
    internal int AddWorker() {
        Interlocked.Increment(ref _workers);

        return Interlocked.Increment(ref _lastTicket);
    }

    /// <summary>
    /// The message wasn't queued again after this worker got it, so no other worker is changing the handling results.
    /// </summary>
    internal bool IsLastQueued(int ticket) => Volatile.Read(ref _lastTicket) == ticket;

    /// <returns>True if no other worker has the message, so its handling results are final.</returns>
    internal bool RemoveWorker() => Interlocked.Decrement(ref _workers) == 0;

    /// <summary>
    /// Also cancels the message with the given token, until <see cref="ReleaseCancellation"/>. A worker can't undo that when
    /// it's done, as the workers after it link to the same token.
    /// </summary>
    internal void LinkCancellation(CancellationToken cancellationToken) {
        var source = CancellationTokenSource.CreateLinkedTokenSource(CancellationToken, cancellationToken);
        _linkedSources    = new(source, _linkedSources);
        CancellationToken = source.Token;
    }

    internal void ReleaseCancellation() {
        for (var linked = _linkedSources; linked != null; linked = linked.Previous) linked.Source.Dispose();

        _linkedSources = null;
    }

    sealed record LinkedSource(CancellationTokenSource Source, LinkedSource? Previous);

    public string? PartitionKey { [PublicAPI] get; internal set; }
    public long    PartitionId  { get;             internal set; }
}
