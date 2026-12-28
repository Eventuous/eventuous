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
            ctx.SetUndecided();
        } catch (Exception e) {
            activity?.SetActivityStatus(ActivityStatus.Error(e));
            ctx.SetPipeFailure(e);
        }

        // Another async filter, such as a partition, can have queued the message again. Its handling results are only final
        // when all the workers are done, so the last one settles it.
        if (!ctx.RemoveWorker()) return;

        try {
            await Settle(ctx, activity).NoContext();
        } finally {
            ctx.ReleaseCancellation();
        }
    }

    static async ValueTask Settle(AsyncConsumeContext ctx, Activity? activity) {
        // Stopping, not failing: the message was never decided, so don't ack it — the next
        // run redelivers it from the checkpoint, or the broker once its lock lapses.
        if (ctx.Undecided) return;

        // Not thrown, as that would replace the original stack trace
        var failure = ctx.PipeFailure;

        if (failure == null && ctx.HasFailed()) {
            failure = ctx.HandlingResults.GetException() ?? new ApplicationException("Event handler failed");

            // Same rule: don't acknowledge. Any other failure, including a self-inflicted cancellation such as an
            // HTTP timeout (TaskCanceledException), is an ordinary one and goes to Nack; what Nack does with it is
            // the subscription's policy, not this filter's.
            if (failure is OperationCanceledException && ctx.CancellationToken.IsCancellationRequested) return;
        }

        if (failure == null) {
            try {
                if (!ctx.HandlingResults.IsPending()) await ctx.Acknowledge().NoContext();
            } catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested) {
                // Same rule: don't acknowledge.
                return;
            } catch (Exception e) {
                failure = e;
            }
        }

        if (failure != null) {
            ctx.LogContext.MessageHandlingFailed(nameof(AsyncHandlingFilter), ctx, failure);
            activity?.SetActivityStatus(ActivityStatus.Error(failure));

            // Guarded: Fail runs the subscription's nack, which is transport-supplied and does throw
            // under ThrowOnError. Unguarded it would take this reader down with it — silently, since
            // nothing observes a channel worker's task until dispose — and the subscription would go on
            // looking healthy while consuming nothing.
            try {
                await ctx.Fail(failure).NoContext();
            } catch (Exception nackFailed) {
                ctx.LogContext.MessageHandlingFailed(nameof(AsyncHandlingFilter), ctx, nackFailed);
            }
        }

        if (activity != null && ctx.WasIgnored()) activity.ActivityTraceFlags = ActivityTraceFlags.None;
    }

    protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
        if (next == null) throw new InvalidOperationException("Concurrent context must have a next filer");

        // Before queueing, as the worker can be done with the message before the write returns
        context.AddWorker();
        var queued = false;

        try {
            queued = await _worker.Write(new(context, next), context.CancellationToken).NoContext();

            // Refused means the worker is stopping — logged so a message vanishing between the pipe and a
            // handler isn't silent.
            if (!queued) context.LogContext.MessageNotQueued(context);
        } finally {
            // Can't be the last one here if another worker sent the message, so that worker still settles it
            if (!queued) context.RemoveWorker();
        }
    }

    readonly record struct WorkerTask(AsyncConsumeContext Context, LinkedListNode<IConsumeFilter> Filter);

    public ValueTask DisposeAsync() {
        // Logger.Configure(_subscriptionId, _loggerFactory);
        // Logger.Current.Info("Stopping the concurrent filter worker");
        return _worker.DisposeAsync();
    }
}
