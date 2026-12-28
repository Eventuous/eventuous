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
/// A partition queues an event and returns before all the handlers are done, so only the partition can settle it.
/// </summary>
public class PartitionedCheckpointTests {
    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(20);

    /// <summary>
    /// The event already has the result of the first handler when the partition returns, and the second one fails later.
    /// </summary>
    [Test]
    public async Task EventFailedBySecondHandlerIsDeliveredAgain(CancellationToken ct) {
        var succeeding = new SucceedingHandler();
        var handler    = new FailFirstEventOnceHandler();
        var store   = new NoOpCheckpointStore();
        var stored  = new ConcurrentQueue<ulong?>();
        store.CheckpointStored += (_, checkpoint) => stored.Enqueue(checkpoint.Position);

        // Each event goes to its own partition
        var pipe = new ConsumePipe()
            .AddDefaultConsumer(succeeding, handler)
            .AddFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition.ToString(), uint.Parse))
            .AddFilterFirst(new ReturnWhenStarted(handler.FirstStarted.Task));

        var subscription = new TwoEventsSubscription(store, pipe);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        // The first event is still being handled when the second one is done
        await handler.SecondHandled.Task.WaitAsync(Timeout, ct);
        handler.FailFirst.SetResult();

        var redelivered = await Wait.Until(() => handler.FirstAttempts == 2, Timeout);
        await subscription.Unsubscribe(_ => { }, ct);
        await subscription.DisposeAsync();

        await Assert.That(redelivered).IsTrue().Because($"the stored checkpoints are [{string.Join(", ", stored)}]");
        await Assert.That(stored.Last()).IsEqualTo(1UL);
    }

    /// <summary>
    /// Controls when the filters before the partitions get the control back.
    /// </summary>
    sealed class ReturnWhenStarted(Task started) : ConsumeFilter<AsyncConsumeContext> {
        protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            await next!.Value.Send(context, next.Next);
            await started.WaitAsync(Timeout);
        }
    }

    sealed class SucceedingHandler : BaseEventHandler {
        public override ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) => new(EventHandlingStatus.Success);
    }

    sealed class FailFirstEventOnceHandler : BaseEventHandler {
        int _firstAttempts;

        public int FirstAttempts => Volatile.Read(ref _firstAttempts);

        public TaskCompletionSource FirstStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource FailFirst { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public TaskCompletionSource SecondHandled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) {
            if (context.GlobalPosition == 1) {
                SecondHandled.TrySetResult();

                return EventHandlingStatus.Success;
            }

            if (Interlocked.Increment(ref _firstAttempts) > 1) return EventHandlingStatus.Success;

            FirstStarted.SetResult();
            await FailFirst.Task;

            throw new InvalidOperationException("Simulated failure of the first event");
        }
    }

    record TestOptions : SubscriptionWithCheckpointOptions;

    sealed class TwoEventsSubscription(ICheckpointStore store, ConsumePipe pipe)
        : EventSubscriptionWithCheckpoint<TestOptions>(
            new() {
                SubscriptionId            = $"partitioned-{Guid.NewGuid()}",
                ThrowOnError              = true,
                CheckpointCommitBatchSize = 1,
                CheckpointCommitDelayMs   = 50
            },
            store,
            pipe,
            1,
            SubscriptionKind.All,
            LoggingExtensions.GetLoggerFactory(),
            null,
            null
        ) {
        protected override async ValueTask Connect(SubscriptionRun run) {
            var checkpoint = await GetCheckpoint(run);
            var start      = checkpoint.Position + 1 ?? 0;
            var pumping    = Task.Run(() => TransportPump.Run(run, () => Pump(run, start), "The pump ended while the connection was up"), CancellationToken.None);

            run.OnDisconnect(_ => new(pumping));
        }

        async Task Pump(SubscriptionRun run, ulong start) {
            for (var i = start; i < 2; i++) {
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

            await run.Ended;
        }
    }
}
