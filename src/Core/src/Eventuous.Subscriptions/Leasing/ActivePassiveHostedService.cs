// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Eventuous.Subscriptions.Leasing;

/// <summary>
/// Drives one active-passive group: acquires the group lease, starts all embedded subscriptions while
/// holding it, renews the lease, and on lease loss or shutdown unsubscribes everything and releases the
/// lease. A holding instance never opens a transport connection for the group's subscriptions.
/// </summary>
public class ActivePassiveHostedService : IHostedService {
    readonly ActivePassiveGroup  _group;
    readonly IServiceProvider    _services;
    readonly ISubscriptionHealth? _health;
    readonly ILogger<ActivePassiveHostedService>? _log;

    /// <summary>The group this service drives; also the lease id.</summary>
    public string GroupName => _group.GroupName;

    CancellationTokenSource? _stop;
    Task?                    _loop;

    // Set while a group is active, completed by OnDropped on a terminal subscription failure.
    TaskCompletionSource? _terminalSignal;

    // The latest renewed lease of the current active phase. RunActive runs once at a time per service,
    // so a plain field is safe; teardown releases it, and its current store token (e.g. a blob ETag) must
    // survive even when HoldGroup exits by throwing.
    Lease _currentLease = null!;

    public ActivePassiveHostedService(
            ActivePassiveGroup  group,
            IServiceProvider     services,
            ISubscriptionHealth? health        = null,
            ILoggerFactory?     loggerFactory = null
        ) {
        _group    = group;
        _services = services;
        _health   = health;
        _log      = loggerFactory?.CreateLogger<ActivePassiveHostedService>();
    }

    public Task StartAsync(CancellationToken cancellationToken) {
        // Fail loud at startup rather than silently acquiring everywhere: a missing lease store in a
        // multi-instance deployment would let every replica run the group's subscriptions at once.
        var leaseStore = ResolveLeaseStore() ?? throw new InvalidOperationException(
            $"Active-passive group '{_group.GroupName}' has no lease store configured. " +
            "Register one globally with services.AddLeaseStore(...) or per group with ap.UseLeaseStore(...)."
        );

        _stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        _loop = Task.Run(() => RunLoop(leaseStore, _stop.Token), CancellationToken.None);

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

    async Task RunLoop(ILeaseStore leaseStore, CancellationToken ct) {
        var options = _services.GetService<IOptions<ActivePassiveOptions>>()?.Value ?? new ActivePassiveOptions();

        var intervals = ActivePassiveIntervals.From(options, _log, _group.GroupName);

        while (!ct.IsCancellationRequested) {
            try {
                var lease = await leaseStore.TryAcquire(_group.GroupName, intervals.LeaseDuration, ct).NoContext();

                if (lease == null) {
                    _log?.LogDebug("Holding: lease {Group} is held by another instance", _group.GroupName);
                }
                else {
                    await RunActive(lease, leaseStore, intervals.LeaseDuration, intervals.RenewInterval, ct).NoContext();
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                // Host shutdown.
            } catch (Exception e) {
                _log?.LogError(e, "Active-passive group {Group} failed, will retry", _group.GroupName);
            }

            if (!ct.IsCancellationRequested) await DelayQuietly(intervals.RetryInterval, ct).NoContext();
        }
    }

    // The active phase. Owns the lease and the subscription list: starts the group's subscriptions while
    // renewing the lease, and whatever ends the hold — lease loss, host stop, terminal subscription
    // failure, startup failure — the finally tears down and releases the latest lease.
    async Task RunActive(Lease lease, ILeaseStore leaseStore, TimeSpan leaseDuration, TimeSpan renewInterval, CancellationToken ct) {
        var subscriptions = _group.Resolvers.Select(r => r(_services)).ToList();

        // Linked to the host token; the finally cancels it on lease loss or shutdown, so an in-progress
        // Subscribe stops instead of connecting without the lease.
        using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        _terminalSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);

        _currentLease = lease;

        var startup   = Task.CompletedTask;
        var leaseLost = false;
        var failed    = false;

        try {
            _log?.LogInformation("Acquired lease {Group}, starting {Count} subscription(s)", _group.GroupName, subscriptions.Count);

            startup = StartSubscriptions(subscriptions, activeCts.Token);

            _group.MarkActive();

            var end = await HoldGroup(startup, leaseStore, leaseDuration, renewInterval, ct).NoContext();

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

            await Teardown(subscriptions, startup, activeCts, leaseLost, leaseStore, removeHealthReports: !failed).NoContext();
        }
    }

    // Renews the lease from the moment it is acquired — including while the group is still coming up,
    // so a slow connect can't let the lease expire mid-startup — until the lease is lost, the host stops,
    // or a subscription terminates on its own. Tracks the latest lease in _currentLease so teardown
    // releases its current store token (e.g. a blob ETag), even when this exits by throwing.
    async Task<GroupEnd> HoldGroup(Task startup, ILeaseStore leaseStore, TimeSpan leaseDuration, TimeSpan renewInterval, CancellationToken ct) {
        // Renew while the group is still coming up.
        while (!startup.IsCompleted) {
            if (!await RenewOnce(leaseStore, leaseDuration, renewInterval, ct).NoContext()) {
                return GroupEnd.LeaseLostDuringStartup;
            }
        }

        // A startup that failed must surface here — holding the lease with nothing running would strand
        // the group until the lease expires.
        await startup.NoContext();

        // Hold the lease until it is lost, the host stops, or a subscription terminates on its own. A
        // terminal failure leaves nothing running, so the group stops and the loop retries — or another
        // replica takes over.
        while (await RenewOnce(leaseStore, leaseDuration, renewInterval, ct).NoContext()) {
            if (_terminalSignal is { } signal && signal.Task.IsCompleted) {
                return GroupEnd.Terminated;
            }
        }

        return GroupEnd.LeaseLost;
    }

    // Tears the active phase down in a fixed order: cancel startup and let it finish (so StopSubscriptions
    // doesn't race an in-flight Subscribe, whose Unsubscribe would no-op on an unpublished session),
    // stop the subscriptions bounded by the lease deadline, then release the lease — which is not
    // proof the subscriptions stopped if the deadline hit first.
    async Task Teardown(List<IMessageSubscription> subscriptions, Task startup, CancellationTokenSource activeCts, bool leaseLost, ILeaseStore leaseStore, bool removeHealthReports) {
        _terminalSignal = null;

        await activeCts.CancelAsync().NoContext();

        try {
            await startup.NoContext();
        } catch (Exception) {
            // Surfaced by HoldGroup; here it only orders teardown after startup.
        }

        // An unsubscribe that outlasts the lease would still be draining events while the replacement
        // holder is already active, so teardown is bounded by the lease deadline.
        using var teardownCts = TeardownDeadline(leaseLost);

        await StopSubscriptions(subscriptions, teardownCts.Token).NoContext();

        if (removeHealthReports) RemoveHealthReports(subscriptions);

        if (teardownCts.IsCancellationRequested) {
            _log?.LogWarning(
                "Teardown of group {Group} did not finish within the lease deadline; transport teardown may still be in progress",
                _group.GroupName
            );
        }

        await ReleaseLease(leaseStore).NoContext();
    }

    enum GroupEnd { LeaseLostDuringStartup, LeaseLost, Terminated }

    // The lease deadline bounds teardown. A lost lease's deadline has already passed, so its budget is
    // zero: stop waiting immediately and let the transport's own teardown budget carry the rest.
    CancellationTokenSource TeardownDeadline(bool leaseLost) {
        var cts       = new CancellationTokenSource();
        var remaining = leaseLost ? TimeSpan.Zero : _currentLease.ExpiresAt - DateTimeOffset.UtcNow;

        if (remaining <= TimeSpan.Zero) cts.Cancel();
        else cts.CancelAfter(remaining);

        return cts;
    }

    // One renew cycle: waits out the renew interval, then renews the current lease. Returns false when the
    // lease was lost; otherwise moves _currentLease to the renewed lease, whose new store token the next
    // renew and the release need.
    async Task<bool> RenewOnce(ILeaseStore leaseStore, TimeSpan leaseDuration, TimeSpan renewInterval, CancellationToken ct) {
        await Task.Delay(renewInterval, ct).NoContext();

        if (await leaseStore.Renew(_currentLease, leaseDuration, ct).NoContext() is not { } renewed) return false;

        _currentLease = renewed;

        return true;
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

    async Task ReleaseLease(ILeaseStore leaseStore) {
        try {
            await leaseStore.Release(_currentLease, CancellationToken.None).NoContext();
        } catch (Exception e) {
            _log?.LogWarning(e, "Failed to release lease {Group}", _group.GroupName);
        }
    }

    // Keyed-first, same fallback shape KeyedServiceProvider gives subscriptions for checkpoint stores:
    // a per-group UseLeaseStore wins, then the global AddLeaseStore default; StartAsync throws if neither.
    ILeaseStore? ResolveLeaseStore() {
        if (_services is IKeyedServiceProvider keyed && keyed.GetKeyedService<ILeaseStore>(_group.GroupName) is { } keyedStore) {
            return keyedStore;
        }

        return _services.GetService<ILeaseStore>();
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
