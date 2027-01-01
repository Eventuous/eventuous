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
    const int EventCount = 5;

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

        using var reported = new ManualResetEventSlim();

        await using var subscription = new BufferingSubscription(new ConsumePipe().AddDefaultConsumer(handler), Timeout);
        await subscription.Subscribe(_ => { }, (_, _, _) => reported.Wait(Timeout), ct);

        await FailSecondEventWhenAllQueued(subscription, handler, ct);
        await Wait.Until(() => handler.Handled.Contains(2), TimeSpan.FromMilliseconds(500));
        var handled = string.Join(",", handler.Handled);
        reported.Set();
        await subscription.Unsubscribe(_ => { }, ct);

        await Assert.That(handled).IsEqualTo("0,1");
    }

    [Test]
    public async Task BufferedEventsAreNotHandledAfterUnsubscribe(CancellationToken ct) {
        var handler      = new RecordingHandler();
        var subscription = new BufferingSubscription(new ConsumePipe().AddDefaultConsumer(handler), Timeout);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        await handler.SecondStarted.Task.WaitAsync(Timeout, ct);
        await subscription.AllQueued.Task.WaitAsync(Timeout, ct);
        await subscription.Unsubscribe(_ => { }, ct);
        handler.Second.SetResult();

        // Waits for the buffer to be empty
        await subscription.DisposeAsync();

        await Assert.That(string.Join(",", handler.Handled)).IsEqualTo("0,1");
    }

    [Test]
    public async Task FailureInOnePartitionStopsOtherPartitions(CancellationToken ct) {
        var handler = new RecordingHandler(holdFirst: true);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // The first partition gets all the events except the second one
        var pipe = new ConsumePipe()
            .AddDefaultConsumer(handler)
            .AddFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition == 1 ? "1" : "0", uint.Parse));

        var subscription = new BufferingSubscription(pipe, Timeout);
        await subscription.Subscribe(_ => { }, (_, _, _) => dropped.TrySetResult(), ct);

        await handler.FirstStarted.Task.WaitAsync(Timeout, ct);
        await FailSecondEventWhenAllQueued(subscription, handler, ct);
        await dropped.Task.WaitAsync(Timeout, ct);
        handler.First.SetResult();
        await subscription.DisposeAsync();

        await Assert.That(string.Join(",", handler.Handled.Order())).IsEqualTo("0,1");
    }

    static async Task FailSecondEventWhenAllQueued(BufferingSubscription subscription, RecordingHandler handler, CancellationToken ct) {
        await handler.SecondStarted.Task.WaitAsync(Timeout, ct);
        await subscription.AllQueued.Task.WaitAsync(Timeout, ct);
        handler.Second.SetException(new InvalidOperationException("Simulated failure of the second event"));
    }

    /// <summary>
    /// Doesn't check the cancellation token, as handlers aren't required to.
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
                    await First.Task;

                    break;
                case 1 when Interlocked.Increment(ref _secondAttempts) == 1:
                    SecondStarted.SetResult();
                    await Second.Task;

                    break;
            }

            return EventHandlingStatus.Success;
        }
    }

    record TestOptions : SubscriptionWithCheckpointOptions;

    sealed class BufferingSubscription(ConsumePipe pipe, TimeSpan retryDelay)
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
            LoggingExtensions.GetLoggerFactory(),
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
