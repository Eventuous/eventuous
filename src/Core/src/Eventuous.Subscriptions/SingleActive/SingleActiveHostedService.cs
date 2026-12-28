// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eventuous.Subscriptions.SingleActive;

/// <summary>
/// Drives one single-active group: acquires the group lease, starts all embedded subscriptions while
/// holding it, renews the lease, and on lease loss or shutdown unsubscribes everything and releases the
/// lease. A holding instance never opens a transport connection for the group's subscriptions.
/// </summary>
public class SingleActiveHostedService : IHostedService {
    readonly SingleActiveGroup  _group;
    readonly IServiceProvider    _services;
    readonly ISubscriptionHealth? _health;
    readonly ILogger<SingleActiveHostedService>? _log;

    /// <summary>The group this service drives; also the lease id.</summary>
    public string GroupName => _group.GroupName;

    CancellationTokenSource? _stop;
    Task?                    _loop;

    // Set while a group is active, completed by OnDropped on a terminal subscription failure.
    TaskCompletionSource? _terminalSignal;

    // The latest renewed lease of the current active phase. RunActive runs once at a time per service,
    // so a plain field is safe; teardown releases it, and its current store token (e.g. a blob lease id)
    // must survive even when HoldGroup exits by throwing.
    Lease _currentLease = null!;

    public SingleActiveHostedService(
            SingleActiveGroup  group,
            IServiceProvider     services,
            ISubscriptionHealth? health        = null,
            ILoggerFactory?     loggerFactory = null
        ) {
        _group    = group;
        _services = services;
        _health   = health;
        _log      = loggerFactory?.CreateLogger<SingleActiveHostedService>();
    }

    public Task StartAsync(CancellationToken cancellationToken) {
        // Fail loud at startup rather than silently acquiring everywhere: a missing lease provider in a
        // multi-instance deployment would let every replica run the group's subscriptions at once.
        var leaseProvider = ResolveLeaseProvider() ?? throw new InvalidOperationException(
            $"Single-active group '{_group.GroupName}' has no lease provider configured. " +
            "Register one globally with services.AddLeaseProvider(...) or per group with ap.UseLeaseProvider(...)."
        );

        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => RunLoop(leaseProvider, _stop.Token), CancellationToken.None);

        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken) {
        if (_stop == null) return;

        await _stop.CancelAsync().NoContext();

        if (_loop != null) {
            try {
                await _loop.WaitAsync(cancellationToken).NoContext();
            } catch (OperationCanceledException) {
                // The caller's token bounded the wait; the loop's own teardown carries on regardless.
            }
        }

        _stop.Dispose();
        _stop = null;
    }

    async Task RunLoop(ILeaseProvider leaseProvider, CancellationToken ct) {
        var options = _services.GetService<IOptions<SingleActiveOptions>>()?.Value ?? new SingleActiveOptions();

        var intervals = SingleActiveIntervals.From(options, _log, _group.GroupName);

        while (!ct.IsCancellationRequested) {
            try {
                var lease = await leaseProvider.TryAcquire(_group.GroupName, intervals.LeaseDuration, ct).NoContext();

                if (lease == null) {
                    _log?.LogDebug("Holding: lease {Group} is held by another instance", _group.GroupName);
                }
                else {
                    await RunActive(lease, leaseProvider, intervals, ct).NoContext();
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                // Host shutdown.
            } catch (Exception e) {
                _log?.LogError(e, "Single-active group {Group} failed, will retry", _group.GroupName);
            }

            if (!ct.IsCancellationRequested) await DelayQuietly(intervals.RetryInterval, ct).NoContext();
        }
    }

    // The active phase. Owns the lease and the subscription list: starts the group's subscriptions while
    // renewing the lease, and whatever ends the hold — lease loss, host stop, terminal subscription
    // failure, startup failure — the finally tears down and releases the latest lease.
    async Task RunActive(Lease lease, ILeaseProvider leaseProvider, SingleActiveIntervals intervals, CancellationToken ct) {
        var subscriptions = _group.Resolvers.Select(r => r(_services)).ToList();

        // Linked to the host token; the finally cancels it on lease loss or shutdown, so an in-progress
        // Subscribe stops instead of connecting without the lease.
        using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        var terminal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _terminalSignal = terminal;

        _currentLease = lease;

        var startup   = Task.CompletedTask;
        var leaseLost = false;
        var failed    = false;

        try {
            _log?.LogInformation("Acquired lease {Group}, starting {Count} subscription(s)", _group.GroupName, subscriptions.Count);

            startup = StartSubscriptions(subscriptions, activeCts.Token);

            _group.MarkActive();

            var end = await HoldGroup(startup, terminal.Task, leaseProvider, intervals, ct).NoContext();

            switch (end) {
                case GroupEnd.LeaseLostDuringStartup:
                    leaseLost = true;
                    _log?.LogWarning("Lost lease {Group} during startup, stopping subscriptions", _group.GroupName);
                    break;
                case GroupEnd.Terminated:
                    failed = true;
                    _log?.LogWarning("A subscription in group {Group} terminated, stopping the group", _group.GroupName);
                    break;
                default:
                    leaseLost = true;
                    _log?.LogWarning("Lost lease {Group}, stopping subscriptions", _group.GroupName);
                    break;
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Host shutdown — a clean end, so teardown removes the health reports.
            throw;
        } catch (Exception) {
            // The phase ended in this instance's own failure — teardown keeps the health reports so
            // the failure stays visible until a later attempt succeeds.
            failed = true;
            throw;
        } finally {
            _group.MarkInactive();

            await Teardown(subscriptions, startup, activeCts, leaseLost, leaseProvider, intervals, removeHealthReports: !failed).NoContext();
        }
    }

    // Renews the lease from the moment it is acquired — including while the group is still coming up,
    // so a slow connect can't let the lease expire mid-startup — until the lease is lost, the host stops,
    // or a subscription terminates on its own. Tracks the latest lease in _currentLease so teardown
    // releases its current store token (e.g. a blob lease id), even when this exits by throwing.
    async Task<GroupEnd> HoldGroup(Task startup, Task terminal, ILeaseProvider leaseProvider, SingleActiveIntervals intervals, CancellationToken ct) {
        // Renew while the group is still coming up, watching for a terminal failure alongside startup:
        // a subscription that drops terminally mid-startup must stop the rest from starting, so the
        // in-flight Subscribe is cancelled via activeCts during teardown rather than left connecting.
        while (!startup.IsCompleted) {
            if (terminal.IsCompleted) return GroupEnd.Terminated;

            if (!await RenewOnce(leaseProvider, intervals.RenewInterval, ct).NoContext())
                return GroupEnd.LeaseLostDuringStartup;
        }

        // A startup that failed must surface here — holding the lease with nothing running would strand
        // the group until the lease expires.
        await startup.NoContext();

        // A terminal failure leaves nothing running, so the group stops and the loop retries — or another
        // replica takes over.
        return await RenewWhile(terminal, leaseProvider, intervals.RenewInterval, ct).NoContext()
            ? GroupEnd.Terminated
            : GroupEnd.LeaseLost;
    }

    // Tears the active phase down in a fixed order: cancel startup and let it finish (so StopSubscriptions
    // doesn't race an in-flight Subscribe, whose Unsubscribe would no-op on an unpublished session),
    // stop the subscriptions, then release the lease. A graceful stop still holds the lease, so it drains
    // while renewing — the same way the hold renews through startup; a lost lease has no budget left, so
    // it stops waiting immediately and the transport's own teardown budget carries the rest. A drain that
    // outlasts the stop timeout leaves the lease to lapse instead of releasing it.
    async Task Teardown(List<IMessageSubscription> subscriptions, Task startup, CancellationTokenSource activeCts, bool leaseLost, ILeaseProvider leaseProvider, SingleActiveIntervals intervals, bool removeHealthReports) {
        _terminalSignal = null;

        await activeCts.CancelAsync().NoContext();

        try {
            await startup.NoContext();
        } catch (Exception) {
            // Surfaced by HoldGroup; here it only orders teardown after startup.
        }

        var letLapse = false;

        if (leaseLost) {
            await StopSubscriptions(subscriptions, new CancellationToken(true)).NoContext();

            _log?.LogWarning("Lost lease {Group}; transport teardown may still be in progress", _group.GroupName);
        } else {
            var end = await StopWhileRenewing(subscriptions, leaseProvider, intervals).NoContext();

            switch (end) {
                case DrainEnd.TimedOut:
                    // Releasing into a drain that may still be running would drop the fence early; letting
                    // the lease lapse keeps it until the natural expiry.
                    letLapse = true;
                    _log?.LogWarning("Stop timeout exceeded for group {Group}; leaving the lease to lapse", _group.GroupName);
                    break;
                case DrainEnd.LeaseLost:
                    _log?.LogWarning("Lost lease {Group} during teardown; transport teardown may still be in progress", _group.GroupName);
                    break;
            }
        }

        if (removeHealthReports) RemoveHealthReports(subscriptions);

        if (!letLapse) await ReleaseLease(leaseProvider).NoContext();
    }

    enum GroupEnd { LeaseLostDuringStartup, LeaseLost, Terminated }

    enum DrainEnd { Drained, LeaseLost, TimedOut }

    // One renew cycle: waits out the renew interval, then renews the current lease. Returns false when the
    // lease was lost; otherwise moves _currentLease to the renewed lease, whose new store token the next
    // renew and the release need.
    async Task<bool> RenewOnce(ILeaseProvider leaseProvider, TimeSpan renewInterval, CancellationToken ct) {
        await Task.Delay(renewInterval, ct).NoContext();

        if (await leaseProvider.Renew(_currentLease, ct).NoContext() is not { } renewed) return false;

        _currentLease = renewed;

        return true;
    }

    // Renews the lease while an operation runs, so a slow operation cannot let the lease expire mid-flight.
    // True when the operation completed while the lease was held, false when the lease was lost first;
    // renew exceptions propagate for the caller to classify.
    async Task<bool> RenewWhile(Task operation, ILeaseProvider leaseProvider, TimeSpan renewInterval, CancellationToken ct) {
        while (!operation.IsCompleted) {
            if (!await RenewOnce(leaseProvider, renewInterval, ct).NoContext()) return false;
        }

        return true;
    }

    // Drains the subscriptions while renewing the lease, so a slow drain cannot let the lease expire
    // mid-teardown. The renew loop is bounded by the stop timeout. Returns how the drain ended.
    async Task<DrainEnd> StopWhileRenewing(List<IMessageSubscription> subscriptions, ILeaseProvider leaseProvider, SingleActiveIntervals intervals) {
        using var stopCts    = new CancellationTokenSource();
        using var timeoutCts = new CancellationTokenSource(intervals.StopTimeout);
        var stopping = StopSubscriptions(subscriptions, stopCts.Token);

        DrainEnd end;

        try {
            end = await RenewWhile(stopping, leaseProvider, intervals.RenewInterval, timeoutCts.Token).NoContext()
                ? DrainEnd.Drained
                : DrainEnd.LeaseLost;
        } catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested) {
            end = DrainEnd.TimedOut;
        } catch (Exception e) {
            // Teardown must still release the lease, so a provider error here means the lease is treated as lost.
            _log?.LogWarning(e, "Failed to renew lease {Group} during teardown", _group.GroupName);
            end = DrainEnd.LeaseLost;
        }

        // Anything but a clean drain cuts the wait short; the transport's own teardown budget carries the rest.
        if (end != DrainEnd.Drained) stopCts.Cancel();

        await stopping.NoContext();

        return end;
    }

    private async Task StartSubscriptions(List<IMessageSubscription> subscriptions, CancellationToken ct) {
        foreach (var subscription in subscriptions) {
            try {
                await subscription.Subscribe(OnSubscribed, OnDropped, ct).NoContext();
            } catch (Exception e) {
                // A Subscribe that throws never fires OnDropped, so without this the health endpoint
                // keeps the previous state.
                _health?.ReportUnhealthy(subscription.SubscriptionId, e);
                throw;
            }
        }
    }

    private async Task StopSubscriptions(List<IMessageSubscription> subscriptions, CancellationToken ct) {
        foreach (var subscription in subscriptions) {
            try {
                await subscription.Unsubscribe(_ => { }, ct).NoContext();
            } catch (Exception e) {
                _log?.LogWarning(e, "Failed to unsubscribe {SubscriptionId}", subscription.SubscriptionId);
            }
        }
    }

    // Clean demotion (lease lost to a successor, host shutdown): drop the reports so the standby
    // shows no stale state. After this instance's own failure the reports stay — they are the
    // evidence that something is wrong, and a later successful attempt overwrites them.
    private void RemoveHealthReports(List<IMessageSubscription> subscriptions) {
        foreach (var subscription in subscriptions) {
            _health?.Remove(subscription.SubscriptionId);
        }
    }

    async Task ReleaseLease(ILeaseProvider leaseProvider) {
        try {
            await leaseProvider.Release(_currentLease, CancellationToken.None).NoContext();
        } catch (Exception e) {
            _log?.LogWarning(e, "Failed to release lease {Group}", _group.GroupName);
        }
    }

    // Keyed-first, same fallback shape KeyedServiceProvider gives subscriptions for checkpoint stores:
    // a per-group UseLeaseProvider wins, then the global AddLeaseProvider default; StartAsync throws if neither.
    ILeaseProvider? ResolveLeaseProvider() {
        if (_services is IKeyedServiceProvider keyed && keyed.GetKeyedService<ILeaseProvider>(_group.GroupName) is { } keyedStore) {
            return keyedStore;
        }

        return _services.GetService<ILeaseProvider>();
    }

    void OnSubscribed(string subscriptionId) => _health?.ReportHealthy(subscriptionId);

    void OnDropped(string subscriptionId, DropReason dropReason, Exception? exception) {
        _health?.ReportUnhealthy(subscriptionId, exception);

        // Terminal = the subscription is down for good, not a recoverable drop: the group must not
        // keep holding its lease with nothing running.
        if (dropReason == DropReason.Terminal) _terminalSignal?.TrySetResult();
    }

    static async Task DelayQuietly(TimeSpan delay, CancellationToken ct) {
        try {
            await Task.Delay(delay, ct).NoContext();
        } catch (OperationCanceledException) {
            // Shutdown raced the delay; the loop condition handles it.
        }
    }
}
