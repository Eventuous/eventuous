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

    // Several async filters can queue the same message, such as the default one and a partition. Their workers finish in
    // any order, and the last one settles the message.
    int           _workers;
    int           _undecided;
    Exception?    _failure;
    LinkedSource? _linkedSources;

    /// <summary>
    /// The first exception thrown in the pipe, as opposed to a failure recorded in the handling results.
    /// </summary>
    internal Exception? PipeFailure => Volatile.Read(ref _failure);

    /// <summary>
    /// Handling was cancelled, so the message must be neither acknowledged nor failed.
    /// </summary>
    internal bool Undecided => Volatile.Read(ref _undecided) != 0;

    internal void SetPipeFailure(Exception exception) => Interlocked.CompareExchange(ref _failure, exception, null);

    internal void SetUndecided() => Volatile.Write(ref _undecided, 1);

    internal void AddWorker() => Interlocked.Increment(ref _workers);

    /// <returns>True if no other worker has the message, so the caller settles it.</returns>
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
