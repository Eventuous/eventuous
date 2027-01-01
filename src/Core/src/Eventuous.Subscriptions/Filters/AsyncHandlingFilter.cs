// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Threading.Channels;
using Eventuous.Diagnostics;

namespace Eventuous.Subscriptions.Filters;

using Channels;
using Context;
using Logging;

public sealed class AsyncHandlingFilter : ConsumeFilter<AsyncConsumeContext>, IAsyncDisposable {
    readonly ConcurrentChannelWorker<WorkerTask> _worker;

    public AsyncHandlingFilter(uint concurrencyLimit, uint bufferSize = 10) {
        var capacity = (int)(concurrencyLimit * bufferSize);

        var options = new BoundedChannelOptions(capacity) {
            SingleReader = concurrencyLimit == 1, SingleWriter = true
        };

        _worker = new(Channel.CreateBounded<WorkerTask>(options), DelayedConsume, (int)concurrencyLimit);
    }

    static async ValueTask DelayedConsume(WorkerTask workerTask, CancellationToken ct) {
        var ctx = workerTask.Context;

        // The worker outlives the run, so it can still have messages of a run that is over. They must not be handled, as
        // the next run delivers them again, after the message that failed.
        if (ctx.RunIsOver) {
            ctx.LogContext.MessageLeftForNextRun(ctx);
            ctx.TrySettle();
            if (ctx.RemoveWorker()) ctx.ReleaseCancellation();

            return;
        }

        using var activity = ctx.Items.GetItem<Activity>(ContextItemKeys.Activity)?.Start();

        // Optimize: Only create linked CTS when both tokens can be canceled and are different (16x perf improvement)
        if (ct.CanBeCanceled && ctx.CancellationToken != ct) {
            if (ctx.CancellationToken.CanBeCanceled) ctx.LinkCancellation(ct);
            else ctx.CancellationToken = ct;
        }

        Logger.Current = ctx.LogContext;

        try {
            await workerTask.Filter.Value.Send(ctx, workerTask.Filter.Next).NoContext();
        } catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested) {
            // Stopping, not failing: the message was never decided, so don't ack it — the next
            // run redelivers it from the checkpoint, or the broker once its lock lapses.
            ctx.TrySettle();
        } catch (Exception e) {
            // Not waiting for the other workers, as they might only stop when the failure ends the run
            if (ctx.TrySettle()) await Fail(ctx, activity, e).NoContext();
            else activity?.SetActivityStatus(ActivityStatus.Error(e));
        }

        // A failure is final, so it doesn't wait for the other workers either
        if (ctx.IsLastQueued(workerTask.Ticket) && ctx.HasFailed() && ctx.TrySettle()) await Settle(ctx, activity).NoContext();

        // Another async filter, such as a partition, can have queued the message again. It's only handled successfully when
        // all the workers are done.
        if (!ctx.RemoveWorker()) return;

        try {
            if (ctx.TrySettle()) await Settle(ctx, activity).NoContext();
        } finally {
            ctx.ReleaseCancellation();
        }

        if (activity != null && ctx.WasIgnored()) activity.ActivityTraceFlags = ActivityTraceFlags.None;
    }

    static async ValueTask Settle(AsyncConsumeContext ctx, Activity? activity) {
        if (ctx.HasFailed()) {
            var exception = ctx.HandlingResults.GetException();

            // Stopping again: don't acknowledge. Any other failure, including a self-inflicted cancellation such as an
            // HTTP timeout (TaskCanceledException), is an ordinary one and goes to Nack; what Nack does with it is the
            // subscription's policy, not this filter's.
            if (exception is OperationCanceledException && ctx.CancellationToken.IsCancellationRequested) return;

            await Fail(ctx, activity, exception ?? new ApplicationException("Event handler failed")).NoContext();

            return;
        }

        if (ctx.HandlingResults.IsPending()) return;

        try {
            await ctx.Acknowledge().NoContext();
        } catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested) {
            // Same rule: don't acknowledge.
        } catch (Exception e) {
            await Fail(ctx, activity, e).NoContext();
        }
    }

    static async ValueTask Fail(AsyncConsumeContext ctx, Activity? activity, Exception exception) {
        ctx.LogContext.MessageHandlingFailed(nameof(AsyncHandlingFilter), ctx, exception);
        activity?.SetActivityStatus(ActivityStatus.Error(exception));

        // Guarded: Fail runs the subscription's nack, which is transport-supplied and does throw
        // under ThrowOnError. Unguarded it would take this reader down with it — silently, since
        // nothing observes a channel worker's task until dispose — and the subscription would go on
        // looking healthy while consuming nothing.
        try {
            await ctx.Fail(exception).NoContext();
        } catch (Exception nackFailed) {
            ctx.LogContext.MessageHandlingFailed(nameof(AsyncHandlingFilter), ctx, nackFailed);
        }
    }

    protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
        if (next == null) throw new InvalidOperationException("Concurrent context must have a next filer");

        // Before queueing, as the worker can be done with the message before the write returns
        var ticket = context.AddWorker();
        var queued = false;

        try {
            queued = await _worker.Write(new(context, next, ticket), context.CancellationToken).NoContext();

            // Refused means the worker is stopping — logged so a message vanishing between the pipe and a
            // handler isn't silent.
            if (!queued) context.LogContext.MessageNotQueued(context);
        } finally {
            // Can't be the last one here if another worker sent the message, so that worker still settles it
            if (!queued) context.RemoveWorker();
        }
    }

    readonly record struct WorkerTask(AsyncConsumeContext Context, LinkedListNode<IConsumeFilter> Filter, int Ticket);

    public ValueTask DisposeAsync() {
        // Logger.Configure(_subscriptionId, _loggerFactory);
        // Logger.Current.Info("Stopping the concurrent filter worker");
        return _worker.DisposeAsync();
    }
}
