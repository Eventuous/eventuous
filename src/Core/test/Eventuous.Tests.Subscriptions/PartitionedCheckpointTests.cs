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
        // The events are acknowledged after the handler is done, so only the checkpoint tells when it's safe to stop
        if (redelivered) await Wait.Until(() => stored.Contains(1UL), Timeout);
        await subscription.Unsubscribe(_ => { }, ct);
        await subscription.DisposeAsync();

        await Assert.That(redelivered).IsTrue().Because($"the stored checkpoints are [{string.Join(", ", stored)}]");
        await Assert.That(stored.Last()).IsEqualTo(1UL);
    }

    /// <summary>
    /// The partition is done with the event, but a filter before it fails after that.
    /// </summary>
    [Test]
    public async Task EventFailedByFilterAfterPartitionIsDeliveredAgain(CancellationToken ct) {
        var filter = new FailFirstEventOnceAfterHandling();
        var store  = new NoOpCheckpointStore();

        var pipe = new ConsumePipe()
            .AddDefaultConsumer(new SucceedingHandler())
            .AddFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition.ToString(), uint.Parse))
            .AddFilterFirst(filter);

        var subscription = new TwoEventsSubscription(store, pipe);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        var stored = await Wait.Until(async () => (await store.GetLastCheckpoint(subscription.SubscriptionId, ct)).Position == 1, Timeout);
        await subscription.Unsubscribe(_ => { }, ct);
        await subscription.DisposeAsync();

        await Assert.That(filter.PartitionWasDone).IsTrue();
        await Assert.That(filter.FirstAttempts).IsEqualTo(2);
        await Assert.That(stored).IsTrue();
    }

    [Test]
    public async Task HandlerInPartitionIsCancelledWhenStopping(CancellationToken ct) {
        var handler = new WaitForCancellationHandler();

        var pipe = new ConsumePipe()
            .AddDefaultConsumer(handler)
            .AddFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition.ToString(), uint.Parse));

        var subscription = new TwoEventsSubscription(new NoOpCheckpointStore(), pipe);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        // The filter before the partitions is done with the first event when the second one is being handled
        var started = await Wait.Until(() => handler.SecondStarted, Timeout);
        await subscription.Unsubscribe(_ => { }, ct);
        var cancelled = await Wait.Until(() => handler.FirstCancelled, TimeSpan.FromSeconds(5));
        handler.Release.SetResult();
        await subscription.DisposeAsync();

        await Assert.That(started).IsTrue();
        await Assert.That(cancelled).IsTrue();
    }

    /// <summary>
    /// The handler only stops when it's cancelled, so the failure must be reported without waiting for it.
    /// </summary>
    [Test]
    public async Task FilterFailureStopsHandlerInPartition(CancellationToken ct) {
        var handler = new WaitForCancellationHandler();
        var dropped = false;

        var pipe = new ConsumePipe()
            .AddDefaultConsumer(handler)
            .AddFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition.ToString(), uint.Parse))
            .AddFilterFirst(new FailWhenHandlerStarted(handler));

        var subscription = new TwoEventsSubscription(new NoOpCheckpointStore(), pipe);
        await subscription.Subscribe(_ => { }, (_, _, _) => Volatile.Write(ref dropped, true), ct);

        var cancelled = await Wait.Until(() => handler.FirstCancelled && Volatile.Read(ref dropped), TimeSpan.FromSeconds(5));
        handler.Release.SetResult();
        await subscription.Unsubscribe(_ => { }, ct);
        await subscription.DisposeAsync();

        await Assert.That(cancelled).IsTrue();
    }

    /// <summary>
    /// The filter only stops when it's cancelled, so the failure must be reported without waiting for it.
    /// </summary>
    [Test]
    public async Task HandlerFailureInPartitionStopsFilter(CancellationToken ct) {
        var filter  = new WaitForCancellationFilter();
        var handler = new FailFirstEventOnceHandler();
        handler.FailFirst.SetResult();

        var pipe = new ConsumePipe()
            .AddDefaultConsumer(handler)
            .AddFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition.ToString(), uint.Parse))
            .AddFilterFirst(filter);

        var subscription = new TwoEventsSubscription(new NoOpCheckpointStore(), pipe);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        var cancelled = await Wait.Until(() => filter.Cancelled, TimeSpan.FromSeconds(5));
        filter.Release.SetResult();
        await subscription.Unsubscribe(_ => { }, ct);
        await subscription.DisposeAsync();

        await Assert.That(cancelled).IsTrue();
    }

    /// <summary>
    /// The first event never gets to a partition, but the checkpoint must not wait for it.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task EventStoppedBeforePartitionIsSettled(bool ignored, CancellationToken ct) {
        var store = new NoOpCheckpointStore();

        var pipe = new ConsumePipe()
            .AddDefaultConsumer(new SucceedingHandler())
            .AddFilterFirst(new PartitioningFilter(2, GetPartitionKey, uint.Parse))
            .AddFilterFirst(new IgnoreFirstEvent(ignored));

        var subscription = new TwoEventsSubscription(store, pipe, false);
        await subscription.Subscribe(_ => { }, (_, _, _) => { }, ct);

        var settled = await Wait.Until(async () => (await store.GetLastCheckpoint(subscription.SubscriptionId, ct)).Position == 1, TimeSpan.FromSeconds(5));
        await subscription.Unsubscribe(_ => { }, ct);
        await subscription.DisposeAsync();

        await Assert.That(settled).IsTrue();

        return;

        static string GetPartitionKey(IMessageConsumeContext context)
            => context.GlobalPosition == 0 ? throw new InvalidOperationException("No partition key") : context.GlobalPosition.ToString();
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

    sealed class IgnoreFirstEvent(bool enabled) : ConsumeFilter<AsyncConsumeContext> {
        protected override ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            if (!enabled || context.GlobalPosition != 0) return next!.Value.Send(context, next.Next);

            context.Ignore<IgnoreFirstEvent>();

            return default;
        }
    }

    sealed class FailFirstEventOnceAfterHandling : ConsumeFilter<AsyncConsumeContext> {
        int _firstAttempts;

        public int FirstAttempts => Volatile.Read(ref _firstAttempts);

        public bool PartitionWasDone { get; private set; }

        protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            await next!.Value.Send(context, next.Next);

            if (context.GlobalPosition != 0 || Interlocked.Increment(ref _firstAttempts) > 1) return;

            PartitionWasDone = await Wait.Until(() => !context.HandlingResults.IsPending(), Timeout);

            throw new InvalidOperationException("Simulated failure of the filter");
        }
    }

    sealed class FailWhenHandlerStarted(WaitForCancellationHandler handler) : ConsumeFilter<AsyncConsumeContext> {
        protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            await next!.Value.Send(context, next.Next);

            if (context.GlobalPosition != 0) return;

            await Wait.Until(() => handler.FirstStarted, Timeout);

            throw new InvalidOperationException("Simulated failure of the filter");
        }
    }

    sealed class WaitForCancellationFilter : ConsumeFilter<AsyncConsumeContext> {
        public bool Cancelled { get; private set; }

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            await next!.Value.Send(context, next.Next);

            if (context.GlobalPosition != 0 || Cancelled) return;

            var cancelled = Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken);
            Cancelled = await Task.WhenAny(cancelled, Release.Task) == cancelled;
        }
    }

    sealed class WaitForCancellationHandler : BaseEventHandler {
        public bool FirstStarted { get; private set; }

        public bool FirstCancelled { get; private set; }

        public bool SecondStarted { get; private set; }

        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) {
            if (context.GlobalPosition == 1) {
                SecondStarted = true;

                return EventHandlingStatus.Success;
            }

            FirstStarted = true;
            var cancelled = Task.Delay(System.Threading.Timeout.Infinite, context.CancellationToken);
            FirstCancelled = await Task.WhenAny(cancelled, Release.Task) == cancelled;

            return EventHandlingStatus.Success;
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

    sealed class TwoEventsSubscription(ICheckpointStore store, ConsumePipe pipe, bool throwOnError = true)
        : EventSubscriptionWithCheckpoint<TestOptions>(
            new() {
                SubscriptionId            = $"partitioned-{Guid.NewGuid()}",
                ThrowOnError              = throwOnError,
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
