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

    // ReSharper disable once CognitiveComplexity
    async ValueTask DelayedConsume(WorkerTask workerTask, CancellationToken ct) {
        var ctx = workerTask.Context;

        using var activity = ctx.Items.GetItem<Activity>(ContextItemKeys.Activity)?.Start();

        // Optimize: Only create linked CTS when both tokens can be canceled and are different (16x perf improvement)
        CancellationTokenSource? cts = null;
        if (ctx.CancellationToken == ct) {
            // Same token, no need to link
        }
        else if (!ct.CanBeCanceled) {
            // Worker token cannot be canceled, use context token as-is
        }
        else if (!ctx.CancellationToken.CanBeCanceled) {
            // Context token cannot be canceled, use worker token
            ctx.CancellationToken = ct;
        }
        else {
            // Both can be canceled and are different - create linked token source
            cts = CancellationTokenSource.CreateLinkedTokenSource(ctx.CancellationToken, ct);
            ctx.CancellationToken = cts.Token;
        }

        Logger.Current = ctx.LogContext;

        try {
            try {
                await workerTask.Filter.Value.Send(ctx, workerTask.Filter.Next).NoContext();

                // Queued again, for example by a partition. That worker might still be handling the message, so
                // the results aren't final, and the message is settled there.
                if (IsQueuedByAnother(ctx)) return;

                if (ctx.HasFailed()) {
                    var exception = ctx.HandlingResults.GetException();

                    switch (exception) {
                        // Stopping, not failing: the message was never decided, so don't ack it — the next
                        // run redelivers it from the checkpoint, or the broker once its lock lapses.
                        case OperationCanceledException when ctx.CancellationToken.IsCancellationRequested:
                            return;

                        case null: throw new ApplicationException("Event handler failed");

                        // Anything else — including a self-inflicted cancellation such as an HTTP timeout
                        // (TaskCanceledException) — is an ordinary failure and goes to Nack; what Nack does
                        // with it is the subscription's policy, not this filter's.
                        default: throw exception;
                    }
                }

                if (!ctx.HandlingResults.IsPending()) await ctx.Acknowledge().NoContext();
            } catch (OperationCanceledException) when (ctx.CancellationToken.IsCancellationRequested) {
                // Same rule: don't acknowledge.
                return;
            } catch (Exception e) {
                ctx.LogContext.MessageHandlingFailed(nameof(AsyncHandlingFilter), workerTask.Context, e);
                activity?.SetActivityStatus(ActivityStatus.Error(e));

                if (IsQueuedByAnother(ctx)) return;

                // Guarded: Fail runs the subscription's nack, which is transport-supplied and does throw
                // under ThrowOnError. Unguarded it would take this reader down with it — silently, since
                // nothing observes a channel worker's task until dispose — and the subscription would go on
                // looking healthy while consuming nothing.
                try {
                    await ctx.Fail(e).NoContext();
                } catch (Exception nackFailed) {
                    ctx.LogContext.MessageHandlingFailed(nameof(AsyncHandlingFilter), workerTask.Context, nackFailed);
                }
            }

            if (activity != null && ctx.WasIgnored()) activity.ActivityTraceFlags = ActivityTraceFlags.None;
        }
        finally {
            cts?.Dispose();
        }
    }

    bool IsQueuedByAnother(AsyncConsumeContext context) => context.SettledBy != this;

    protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
        if (next == null) throw new InvalidOperationException("Concurrent context must have a next filer");

        var previous = context.SettledBy;

        // Before queueing, as the worker can be done with the message before the write returns
        context.SettledBy = this;

        try {
            // Refused means the worker is stopping — logged so a message vanishing between the pipe and a
            // handler isn't silent.
            if (!await _worker.Write(new(context, next), context.CancellationToken).NoContext()) {
                context.LogContext.MessageNotQueued(context);
            }
        } catch (Exception) {
            // Not queued, so it's still up to the worker that sent it here
            context.SettledBy = previous;

            throw;
        }
    }

    readonly record struct WorkerTask(AsyncConsumeContext Context, LinkedListNode<IConsumeFilter> Filter);

    public ValueTask DisposeAsync() {
        // Logger.Configure(_subscriptionId, _loggerFactory);
        // Logger.Current.Info("Stopping the concurrent filter worker");
        return _worker.DisposeAsync();
    }
}
