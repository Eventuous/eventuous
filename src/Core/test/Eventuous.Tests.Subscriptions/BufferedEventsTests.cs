// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using LoggingExtensions = Eventuous.TestHelpers.TUnit.Logging.LoggingExtensions;

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// The handling filter outlives the run, so events that are still in its buffer when the run ends must not reach the
/// handlers. The next run delivers them again, in order.
/// </summary>
public class BufferedEventsTests {
    const int    EventCount         = 5;
    const string SecondEventFailure = "Simulated failure of the second event";

    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    [Test]
    public async Task FailedEventIsHandledAgainBeforeLaterEvents(CancellationToken ct) {
        var handler = new RecordingHandler();

        await using var subscription = new BufferingSubscription(new ConsumePipe().AddDefaultConsumer(handler), TimeSpan.FromMilliseconds(20));
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        await FailSecondEventWhenAllQueued(subscription, handler, ct);
        await Wait.Until(() => handler.Handled.Contains(EventCount - 1), Timeout);
        await subscription.Unsubscribe(_ => { }, ct);

        await Assert.That(string.Join(",", handler.Handled)).IsEqualTo("0,1,1,2,3,4");
    }

    /// <summary>
    /// The run's token is only cancelled after the drop is reported, so the handler can't rely on it to refuse an event.
    /// </summary>
    [Test]
    public async Task LaterEventIsNotHandledWhileTokenIsStillLive(CancellationToken ct) {
        var handler = new RecordingHandler();

        var logs    = new CapturingLoggerFactory(LogLevel.Trace);

        using var reported = new ManualResetEventSlim();

        await using var subscription = new BufferingSubscription(new ConsumePipe().AddDefaultConsumer(handler), Timeout, logs);
        await subscription.Subscribe(_ => { }, (_, _, _) => reported.Wait(Timeout), ct);

        await FailSecondEventWhenAllQueued(subscription, handler, ct);
        var done    = await LaterEventsAreDone(handler, logs);
        var handled = string.Join(",", handler.Handled);
        reported.Set();
        await subscription.Unsubscribe(_ => { }, ct);

        await Assert.That(done).IsTrue();
        await Assert.That(handled).IsEqualTo("0,1");
    }

    [Test]
    public async Task BufferedEventsAreNotHandledAfterUnsubscribe(CancellationToken ct) {
        var handler = new RecordingHandler();
        var logs    = new CapturingLoggerFactory(LogLevel.Trace);

        await using var subscription = new BufferingSubscription(new ConsumePipe().AddDefaultConsumer(handler), Timeout, logs);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        await handler.SecondStarted.Task.WaitAsync(Timeout, ct);
        await subscription.AllQueued.Task.WaitAsync(Timeout, ct);
        await subscription.Unsubscribe(_ => { }, ct);
        handler.Second.SetResult();

        await Assert.That(await LaterEventsAreDone(handler, logs)).IsTrue();
        await Assert.That(string.Join(",", handler.Handled)).IsEqualTo("0,1");
    }

    [Test]
    public async Task FailureInOnePartitionStopsOtherPartitions(CancellationToken ct) {
        var handler = new RecordingHandler(holdFirst: true);
        var dropped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var queued  = new CountPassed();
        var logs    = new CapturingLoggerFactory(LogLevel.Trace);

        // The first partition gets all the events except the second one
        var pipe = new ConsumePipe()
            .AddDefaultConsumer(handler)
            .AddFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition == 1 ? "1" : "0", uint.Parse))
            .AddFilterFirst(queued);

        await using var subscription = new BufferingSubscription(pipe, Timeout, logs);
        await subscription.Subscribe(_ => { }, (_, _, exception) => dropped.TrySetResult(exception), ct);

        await handler.FirstStarted.Task.WaitAsync(Timeout, ct);

        // All the events are in the partitions
        await Assert.That(await Wait.Until(() => queued.Count == EventCount, Timeout)).IsTrue();
        await FailSecondEventWhenAllQueued(subscription, handler, ct);
        var failure = await dropped.Task.WaitAsync(Timeout, ct);
        handler.First.SetResult();

        await Assert.That(await LaterEventsAreDone(handler, logs)).IsTrue();
        // The first event can also fail, if it waits for too long
        await Assert.That(failure?.Message).IsEqualTo(SecondEventFailure);
        await Assert.That(string.Join(",", handler.Handled.Order())).IsEqualTo("0,1");
    }

    /// <summary>
    /// Cancelling one message doesn't end the run, so nothing would deliver the message again.
    /// </summary>
    [Test]
    public async Task CancelledMessageIsHandledWhenRunIsLive(CancellationToken ct) {
        var handler = new RecordingHandler();
        var cancel  = new CancelMessage(2);

        var pipe = new ConsumePipe()
            .AddDefaultConsumer(handler)
            .AddFilterFirst(new PartitioningFilter(1))
            .AddFilterFirst(cancel);

        await using var subscription = new BufferingSubscription(pipe, Timeout);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        // The partition is still busy with the second event
        await cancel.Cancelled.Task.WaitAsync(Timeout, ct);
        handler.Second.SetResult();
        await Wait.Until(() => handler.Handled.Contains(EventCount - 1), Timeout);
        await subscription.Unsubscribe(_ => { }, ct);

        await Assert.That(string.Join(",", handler.Handled)).IsEqualTo("0,1,2,3,4");
    }

    /// <summary>
    /// The events after the second one are either handled or left for the next run.
    /// </summary>
    static Task<bool> LaterEventsAreDone(RecordingHandler handler, CapturingLoggerFactory logs)
        => Wait.Until(() => handler.Handled.Contains(EventCount - 1) || logs.Count("its run is over") == EventCount - 2, Timeout);

    static async Task FailSecondEventWhenAllQueued(BufferingSubscription subscription, RecordingHandler handler, CancellationToken ct) {
        await handler.SecondStarted.Task.WaitAsync(Timeout, ct);
        await subscription.AllQueued.Task.WaitAsync(Timeout, ct);
        handler.Second.SetException(new InvalidOperationException(SecondEventFailure));
    }

    sealed class CountPassed : ConsumeFilter<AsyncConsumeContext> {
        int _count;

        public int Count => Volatile.Read(ref _count);

        protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            await next!.Value.Send(context, next.Next);
            Interlocked.Increment(ref _count);
        }
    }

    /// <summary>
    /// Queues the message first, as a message that is already cancelled can't be queued.
    /// </summary>
    sealed class CancelMessage(ulong position) : ConsumeFilter<AsyncConsumeContext> {
        public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            if (context.GlobalPosition != position) {
                await next!.Value.Send(context, next.Next);

                return;
            }

            using var source = CancellationTokenSource.CreateLinkedTokenSource(context.CancellationToken);
            context.CancellationToken = source.Token;
            await next!.Value.Send(context, next.Next);
            await source.CancelAsync();
            Cancelled.SetResult();
        }
    }

    /// <summary>
    /// Doesn't check the cancellation token, as handlers aren't required to. The waits are limited, as disposing the
    /// subscription would otherwise never return when a test fails before it releases the handler.
    /// </summary>
    sealed class RecordingHandler(bool holdFirst = false) : BaseEventHandler {
        int _secondAttempts;

        public ConcurrentQueue<int> Handled { get; } = new();

        public TaskCompletionSource First { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource Second { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) {
            Handled.Enqueue((int)context.GlobalPosition);

            switch (context.GlobalPosition) {
                case 0 when holdFirst:
                    FirstStarted.SetResult();
                    await First.Task.WaitAsync(Timeout);

                    break;
                case 1 when Interlocked.Increment(ref _secondAttempts) == 1:
                    SecondStarted.SetResult();
                    await Second.Task.WaitAsync(Timeout);

                    break;
            }

            return EventHandlingStatus.Success;
        }
    }

    record TestOptions : SubscriptionWithCheckpointOptions;

    sealed class BufferingSubscription(ConsumePipe pipe, TimeSpan retryDelay, ILoggerFactory? loggerFactory = null)
        : EventSubscriptionWithCheckpoint<TestOptions>(
            new() {
                SubscriptionId            = $"buffered-{Guid.NewGuid()}",
                ThrowOnError              = true,
                RetryDelay                = retryDelay,
                CheckpointCommitBatchSize = 1,
                CheckpointCommitDelayMs   = 10
            },
            new NoOpCheckpointStore(),
            pipe,
            1,
            SubscriptionKind.All,
            loggerFactory ?? LoggingExtensions.GetLoggerFactory(),
            null,
            null
        ) {
        public TaskCompletionSource AllQueued { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async ValueTask Connect(SubscriptionRun run) {
            var checkpoint = await GetCheckpoint(run);
            var start      = checkpoint.Position + 1 ?? 0;
            var pumping    = Task.Run(() => TransportPump.Run(run, () => Pump(run, start), "The pump ended while the connection was up"), CancellationToken.None);

            run.OnDisconnect(_ => new(pumping));
        }

        async Task Pump(SubscriptionRun run, ulong start) {
            for (var i = start; i < EventCount; i++) {
                var context = new MessageConsumeContext(
                    Guid.NewGuid().ToString(),
                    "TestEvent",
                    "application/json",
                    "test-stream",
                    i,
                    i,
                    i,
                    run.NextSequence(),
                    DateTime.UtcNow,
                    new { Number = i },
                    new(),
                    Options.SubscriptionId,
                    run.Token
                ) { LogContext = Log };

                await HandleInternal(run, context);
            }

            AllQueued.TrySetResult();
            await run.Ended;
        }
    }
}
