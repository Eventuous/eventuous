// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using System.Runtime.InteropServices;
using System.Text;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.Filters;
using Eventuous.Subscriptions.Logging;
using Microsoft.Extensions.Logging;

namespace Eventuous.Sql.Base.Subscriptions;

/// <summary>
/// Base class for subscriptions that use relational databases and ADO.NET
/// </summary>
/// <param name="options">Subscription options</param>
/// <param name="checkpointStore">Checkpoint store for the subscription</param>
/// <param name="consumePipe">Pre-populated consume pipe</param>
/// <param name="concurrencyLimit">Limit the number of concurrent consumers</param>
/// <param name="kind">All or Stream</param>
/// <param name="loggerFactory">Logger factory (optional)</param>
/// <param name="eventSerializer">Event serializer (optional)</param>
/// <param name="metaSerializer">Metadata serializer (optional)</param>
/// <typeparam name="TOptions">Subscription options type</typeparam>
/// <typeparam name="TConnection"></typeparam>
public abstract class SqlSubscriptionBase<TOptions, TConnection>(
        TOptions             options,
        ICheckpointStore     checkpointStore,
        ConsumePipe          consumePipe,
        int                  concurrencyLimit,
        SubscriptionKind     kind,
        ILoggerFactory?      loggerFactory,
        IEventSerializer?    eventSerializer,
        IMetadataSerializer? metaSerializer
    )
    : EventSubscriptionWithCheckpoint<TOptions>(options, checkpointStore, consumePipe, concurrencyLimit, kind, loggerFactory, eventSerializer, metaSerializer),
        IMeasuredSubscription
    where TOptions : SqlSubscriptionOptionsBase where TConnection : DbConnection {
    /// <summary>
    /// Create and open the SQL connection
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    protected abstract ValueTask<TConnection> OpenConnection(CancellationToken cancellationToken);

    /// <summary>
    /// Prepares a command to poll the messages table for new records
    /// </summary>
    /// <param name="connection">Connection that can be used to create the command</param>
    /// <param name="start">Starting position</param>
    /// <returns></returns>
    protected abstract DbCommand PrepareCommand(TConnection connection, long start);

    /// <summary>
    /// Returns true if the SQL operation returned a transient exception
    /// </summary>
    /// <param name="exception"></param>
    /// <returns></returns>
    protected abstract bool IsTransient(Exception exception);

    /// <summary>
    /// Returns true if the subscription is stopping
    /// </summary>
    /// <param name="exception"></param>
    /// <returns></returns>
    protected virtual bool IsStopping(Exception exception) => exception is OperationCanceledException;

    // ReSharper disable once CognitiveComplexity

    /// <param name="NextVisible">Position of the event after the gap when it was found, so everything before it was missing</param>
    /// <param name="FirstSeen">When the gap was found</param>
    private record GapRange(long NextVisible, DateTime FirstSeen);

    /// <param name="Position">The first missing position</param>
    /// <param name="Range">The whole gap, which stays the same when the subscription moves to its next missing position</param>
    /// <param name="LastResult">Outcome of the latest attempt to handle the position, if there was one</param>
    private record DetectedGap(long Position, GapRange Range, GapHandlingResult? LastResult = null);

    /// <summary>
    /// The polling loop. Its only clean exit is a stop request; every other exit is a fault the pump in
    /// <see cref="Connect"/> reads as a drop.
    /// </summary>
    async Task Poll(SubscriptionRun run, long start, CancellationToken cancellationToken) {
        DetectedGap? gap      = null;
        GapRange?    gapRange = null; // the latest one, kept when a position in it is resolved or skipped

        var retryCount   = 0;
        var currentDelay = Options.Polling.MinIntervalMs;

        try {
            await ExecutePollCycle();
        } finally {
            Log.InfoLog?.Log("Polling query stopped");
        }

        return;

        async Task<PollingResult> PollOnce() {
            try {
                // Releases the connection before handling a gap, which needs one too
                var received = await ReadAndHandleEvents().NoContext();

                // If a gap persists beyond timeout, attempt provider-specific remediation (e.g. tombstone insert).
                if (Kind == SubscriptionKind.All && gap != null && Options.GapHandlingTimeoutMs != null) {
                    var gapAge = DateTime.UtcNow - gap.Range.FirstSeen;

                    if (gapAge.TotalMilliseconds >= Options.GapHandlingTimeoutMs.Value) {
                        var result = await HandleGapTimeout(gap.Position, start, cancellationToken).NoContext();
                        gap = gap with { LastResult = result };
                    }
                }

                return new(true, gap != null && received == 0, received);
            } catch (Exception e) {
                // IsStopping alone isn't enough: providers can report unrelated aborts (e.g. SQL Server's
                // "Operation cancelled by user.") with the same shape, so only trust it once the token agrees.
                if (IsStopping(e) && cancellationToken.IsCancellationRequested) return new(false, false, 0);

                if (IsTransient(e)) {
                    return new(true, true, 0);
                }

                // Let it propagate instead of reporting here too — a faulted pump is already a drop.
                throw;
            }
        }

        async Task<int> ReadAndHandleEvents() {
            await using var connection = await OpenConnection(cancellationToken).NoContext();
            await using var cmd        = PrepareCommand(connection, start);
            await using var reader     = await cmd.ExecuteReaderAsync(cancellationToken).NoContext();

            var result = reader.ReadEvents(cancellationToken);

            var received = 0;

            await foreach (var persistedEvent in result.NoContext(cancellationToken)) {
                // For All subscriptions we need to ensure we don't skip not-yet-committed events from other concurrent transactions.
                // If we observe a gap in the global position sequence, we stop processing further events in this poll cycle
                // and will retry on the next poll. This prevents advancing the checkpoint beyond an uncommitted (invisible) row.
                if (Kind == SubscriptionKind.All) {
                    // ReSharper disable AccessToModifiedClosure
                    if (gap != null && CanSkipFailedPosition(gap, persistedEvent)) {
                        // The attempt says nothing about the other missing positions, so they get their own ones
                        start = gap.Position;
                        received++; // it's progress, so the next poll must not wait
                    }

                    gap = DetectGap(start, persistedEvent, gap, gapRange);
                    // ReSharper restore AccessToModifiedClosure

                    if (gap != null) {
                        gapRange = gap.Range;

                        break;
                    }
                }

                if (!ShouldSkipEvent(persistedEvent)) {
                    await HandleInternal(run, ToConsumeContext(run, persistedEvent, cancellationToken)).NoContext();
                }

                start = MoveStart(persistedEvent);
                received++;
            }

            return received;
        }

        async Task ExecutePollCycle() {
            while (!cancellationToken.IsCancellationRequested) {
                var result = await PollOnce().NoContext();

                if (!result.Continue) return;

                if (result.Retry) {
                    await Task.Delay(Options.Retry.InitialDelayMs * retryCount++, cancellationToken).NoContext();

                    continue;
                }

                retryCount = 0;

                // Poll again immediately if we received events
                if (result.ReceivedEvents > 0) {
                    currentDelay = Options.Polling.MinIntervalMs;

                    continue;
                }

                // Otherwise, wait a bit
                // Exponentially increase delay but do not exceed maxDelay
                currentDelay = Math.Min((int)(currentDelay * Options.Polling.GrowFactor), Options.Polling.MaxIntervalMs);
                await Task.Delay(currentDelay, cancellationToken).NoContext();
            }
        }
    }

    /// <summary>
    /// Global position of the first event in an empty store. A subscription that starts from the beginning waits for
    /// this position, so the value must match the identity seed of the messages table. Default is 1.
    /// </summary>
    protected virtual long FirstGlobalPosition => 1;

    DetectedGap? DetectGap(long start, PersistedEvent persistedEvent, DetectedGap? previousGap, GapRange? previousRange) {
        var expectedNext = start < 0 ? FirstGlobalPosition : start + 1;

        if (persistedEvent.GlobalPosition <= expectedNext) return null;

        // Evaluated on every poll rather than only when the gap is first seen, and ahead of the held-gap
        // branch below, which returns without reaching it. A gap whose following event has aged past the
        // threshold is abandoned however long it has been held; with neither timeout configured this is the
        // only thing that releases a position no transaction will ever fill.
        if (Options.GapAgeThresholdMs != null
         && (DateTime.UtcNow - persistedEvent.Created).TotalMilliseconds >= Options.GapAgeThresholdMs.Value) {
            return null;
        }

        // The gap we are already holding. Keep the original FirstSeen, so the skip timeout can actually expire:
        // reporting it as a new gap would restart the timer on every poll and hold the subscription forever
        // on a position no transaction will ever fill (a rolled back append still consumes the sequence value).
        if (previousGap?.Position == expectedNext) {
            if (Options.GapSkipTimeoutMs == null) return previousGap;

            if (DateTime.UtcNow - previousGap.Range.FirstSeen < TimeSpan.FromMilliseconds(Options.GapSkipTimeoutMs.Value)) return previousGap;

            // Remediation resolves the position safely, unlike skipping it, so it gets its chance first.
            // A position that it failed to resolve is skipped on its own, see CanSkipFailedPosition.
            return Options.GapHandlingTimeoutMs != null ? previousGap : null;
        }

        // The next missing position of the same gap. It has been missing since the gap was found, so the timeouts don't
        // start again, regardless of what happened to the positions before it.
        return new DetectedGap(
            expectedNext,
            previousRange != null && expectedNext < previousRange.NextVisible ? previousRange : new(persistedEvent.GlobalPosition, DateTime.UtcNow)
        );
    }

    /// <summary>
    /// Only a failed attempt allows skipping the position. When the latest attempt found that the append might still be
    /// open, skipping the position could lose its event.
    /// </summary>
    bool CanSkipFailedPosition(DetectedGap gap, PersistedEvent persistedEvent)
        => gap.LastResult == GapHandlingResult.Failed
         && persistedEvent.GlobalPosition > gap.Position
         && Options.GapSkipTimeoutMs != null
         && DateTime.UtcNow - gap.Range.FirstSeen >= TimeSpan.FromMilliseconds(Options.GapSkipTimeoutMs.Value);

    /// <summary>
    /// Starts the subscription
    /// </summary>
    /// <param name="run">The run being connected; reassigned every call, since a run is repeatable on this instance.</param>
    protected override async ValueTask Connect(SubscriptionRun run) {
        await BeforeSubscribe(run.Token).NoContext();
        var checkpoint = await GetCheckpoint(run).NoContext();
        var position   = checkpoint.Position;

        if (checkpoint.IsEmpty && Options.StartFrom == InitialPosition.Latest) {
            if (!_startedOnEmpty) {
                position        = await GetLatestPosition(run.Token).NoContext();
                _startedOnEmpty = position == null;
            }

            checkpoint = _startedOnEmpty ? Checkpoint.StartOfStream(SubscriptionId) : new(SubscriptionId, position);
            await CheckpointStore.StoreCheckpoint(checkpoint, true, run.Token).NoContext();
        }

        // Local rather than a field: a later Connect on this instance must not move the position under a
        // loop that is still winding down.
        var start = position.HasValue ? (long)position : -1;

        // Runs on its own task so Connect never blocks; classified here because nothing else observes this task.
        var pumping = Task.Run(
            async () => {
                try {
                    await Poll(run, start, run.Token).NoContext();
                } catch (Exception) when (run.Token.IsCancellationRequested) {
                    // This run's own token asked for it: graceful, not a drop.
                } catch (Exception e) {
                    // Any other cancellation (an inner deadline, a WaitAsync timeout) is a real drop cause.
                    run.Fail(DropReason.ServerError, e);
                }
            },
            CancellationToken.None
        );

        // No handle of its own to release: registered purely to join the loop before the next Connect starts.
        run.OnDisconnect(_ => new(pumping));
    }

    // Set when the subscription started from the latest position with nothing to read, and there is no position before
    // the first event. Everything that appears later is new, so a reconnect must read from the beginning instead of
    // looking for the latest position again. The stored checkpoint says the same, but storing it can fail, and custom
    // checkpoint stores might not support it.
    bool _startedOnEmpty;

    /// <summary>
    /// Returns the position to start after, or null when the subscription must read from the very first event.
    /// </summary>
    async Task<ulong?> GetLatestPosition(CancellationToken cancellationToken) {
        var last = await ReadLastPosition(cancellationToken).NoContext();

        if (last.HasValue) return (ulong)last.Value;

        // Nothing to read yet. Zero can be the position of the first event, so it can't be used to say "no events".
        var first = Kind == SubscriptionKind.All ? FirstGlobalPosition : 0;

        return first > 0 ? (ulong)(first - 1) : null;
    }

    /// <summary>
    /// This function is called before the subscription starts.
    /// </summary>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    protected virtual Task BeforeSubscribe(CancellationToken cancellationToken) => Task.CompletedTask;

    long MoveStart(PersistedEvent evt) => Kind switch {
        SubscriptionKind.All    => evt.GlobalPosition,
        SubscriptionKind.Stream => evt.StreamPosition
    };

    MessageConsumeContext ToConsumeContext(SubscriptionRun run, PersistedEvent evt, CancellationToken cancellationToken) {
        Logger.Current = Log;

        var data = DeserializeData(ContentType, evt.MessageType, Encoding.UTF8.GetBytes(evt.JsonData), evt.StreamName!, (ulong)evt.StreamPosition);

        // A payload-less context is acknowledged without entering the pipe, so its metadata would never be read
        var meta = data is null ? null
            : evt.JsonMetadata == null ? new()
            : MetadataSerializer.DeserializeMeta(Options, Encoding.UTF8.GetBytes(evt.JsonMetadata), evt.StreamName!, (ulong)evt.StreamPosition);

        return AsContext(run, evt, data, meta, cancellationToken);
    }

    MessageConsumeContext AsContext(SubscriptionRun run, PersistedEvent evt, object? e, Metadata? meta, CancellationToken cancellationToken)
        => Kind switch {
            SubscriptionKind.Stream => new(
                evt.MessageId.ToString(),
                evt.MessageType,
                ContentType,
                evt.StreamName!,
                (ulong)evt.StreamPosition,
                (ulong)evt.StreamPosition,
                (ulong)evt.GlobalPosition,
                run.NextSequence(),
                evt.Created,
                e,
                meta,
                Options.SubscriptionId,
                cancellationToken
            ),
            SubscriptionKind.All => new(
                evt.MessageId.ToString(),
                evt.MessageType,
                ContentType,
                RequireStreamName(evt.StreamName),
                (ulong)evt.StreamPosition,
                (ulong)evt.StreamPosition,
                (ulong)evt.GlobalPosition,
                run.NextSequence(),
                evt.Created,
                e,
                meta,
                Options.SubscriptionId,
                cancellationToken
            )
        };

    static string RequireStreamName(string? streamName) {
        ArgumentException.ThrowIfNullOrWhiteSpace(streamName);

        return streamName;
    }

    const string ContentType = "application/json";

    /// <summary>
    /// Provider-specific hook: attempt to resolve a persistent gap (e.g. insert tombstone rows).
    /// Base implementation does nothing and returns <see cref="GapHandlingResult.Failed"/>.
    /// Implementations should be idempotent; this method may be called repeatedly until the gap is naturally filled by the original row becoming visible or by a remedial action (like tombstone insertion).
    /// </summary>
    /// <param name="gapPosition">The missing global position</param>
    /// <param name="currentStart">Current start pointer</param>
    /// <param name="cancellationToken"></param>
    /// <returns>The outcome, which decides if the gap can be skipped when <see cref="SqlSubscriptionOptionsBase.GapSkipTimeoutMs"/> expires</returns>
    protected virtual ValueTask<GapHandlingResult> HandleGapTimeout(long gapPosition, long currentStart, CancellationToken cancellationToken)
        => ValueTask.FromResult(GapHandlingResult.Failed);

    /// <summary>
    /// Determine if the event should be skipped instead of dispatched to user handlers.
    /// Base implementation returns false; providers can override.
    /// </summary>
    /// <param name="evt"></param>
    /// <returns></returns>
    protected virtual bool ShouldSkipEvent(PersistedEvent evt) => false;

    [StructLayout(LayoutKind.Auto)]
    readonly record struct PollingResult(bool Continue, bool Retry, int ReceivedEvents);

    /// <summary>Override to share end-of-stream reads for subscriptions with the same source.</summary>
    public virtual object? EndOfStreamSourceKey => null;

    /// <summary>
    /// Creates an opaque source key from the given parts. Keys are equal when all their parts are equal.
    /// The parts can be sensitive, as the key doesn't expose them.
    /// </summary>
    /// <param name="parts">Everything that identifies the source, like the connection, schema, and stream</param>
    protected static object CreateEndOfStreamSourceKey(params object?[] parts) => new EndOfStreamSourceKey([.. parts]);

    GetSubscriptionEndOfStream IMeasuredSubscription.GetMeasure() => GetSubscriptionEndOfStream;

    /// <summary>
    /// Prepares a command that returns the position the subscription gap is measured against: the last global
    /// position for an <see cref="SubscriptionKind.All"/> subscription, or the last position within the subscribed
    /// stream for a <see cref="SubscriptionKind.Stream"/> one. The position is read from the first column of the
    /// first row and may be <c>NULL</c> when there is nothing to measure yet.
    /// </summary>
    /// <param name="connection">Connection that can be used to create the command</param>
    /// <remarks>
    /// The measure is also handed to the metrics observer, which can invoke it before the subscription has ever
    /// connected, so the command must not depend on state resolved in <see cref="BeforeSubscribe"/>.
    /// </remarks>
    protected abstract DbCommand PrepareEndOfStreamCommand(TConnection connection);

    async ValueTask<EndOfStream> GetSubscriptionEndOfStream(CancellationToken cancellationToken) {
        try {
            var position = await ReadLastPosition(cancellationToken).NoContext();

            return new(SubscriptionId, (ulong)(position ?? 0), DateTime.UtcNow);
        } catch (Exception e) {
            Log.WarnLog?.Log(e, "Failed to get end of stream");

            return EndOfStream.Invalid;
        }
    }

    /// <summary>
    /// Reads the position of the last event, or null when there are no events.
    /// </summary>
    async Task<long?> ReadLastPosition(CancellationToken cancellationToken) {
        await using var connection = await OpenConnection(cancellationToken).NoContext();
        await using var cmd        = PrepareEndOfStreamCommand(connection);
        await using var reader     = await cmd.ExecuteReaderAsync(cancellationToken).NoContext();

        // MAX(...) returns NULL on an empty table, and providers may return the position column as either
        // Int32 or Int64, so guard against DBNull and convert rather than calling the strict GetInt64.
        return await reader.ReadAsync(cancellationToken).NoContext() && reader[0] is not DBNull
            ? Convert.ToInt64(reader[0])
            : null;
    }
}
