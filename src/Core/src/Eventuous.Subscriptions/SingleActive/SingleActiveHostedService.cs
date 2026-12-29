// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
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
///
/// Transient retries are handled inside each subscription (bounded by
/// <see cref="SubscriptionOptions.MaxConsecutiveFailures"/>, set from
/// <see cref="SingleActiveOptions.MaxConsecutiveFailures"/> unless overridden per subscription).
/// The group holds and renews the lease throughout, so another replica can't start the same
/// subscriptions mid-retry. When a subscription exhausts its retries and stops (detected by polling
/// <see cref="IMessageSubscription.IsRunning"/>), the group yields the lease and rejoins as a holding
/// instance after <see cref="SingleActiveOptions.CircuitBreakerDelay"/>.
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
                    var end = await RunActive(lease, leaseProvider, intervals, ct).NoContext();

                    if (end == ActiveEnd.CircuitBreakerOpen) {
                        _log?.LogWarning(
                            "Circuit breaker open for group {Group}; cooling down for {Delay} before rejoining",
                            _group.GroupName, intervals.CircuitBreakerDelay
                        );
                        await DelayQuietly(intervals.CircuitBreakerDelay, ct).NoContext();
                    }
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
                // Host shutdown.
            } catch (Exception e) {
                _log?.LogError(e, "Single-active group {Group} failed, will retry", _group.GroupName);
            }

            if (!ct.IsCancellationRequested) await DelayQuietly(intervals.RetryInterval, ct).NoContext();
        }
    }

    enum ActiveEnd { LeaseLost, CircuitBreakerOpen }

    // The active phase. Owns the lease and the subscription list. Starts all subscriptions (propagating
    // the group's MaxConsecutiveFailures to each), then holds the lease and renews while polling
    // IsRunning. Transient retries happen inside each subscription's supervisor loop while the group
    // holds the lease. When a subscription exhausts its retries and stops, or startup fails, the group
    // yields the lease. Lease loss and host shutdown are always terminal. Whatever the exit, the finally
    // tears down and releases the lease.
    async Task<ActiveEnd> RunActive(Lease lease, ILeaseProvider leaseProvider, SingleActiveIntervals intervals, CancellationToken ct) {
        var subscriptions = _group.Resolvers.Select(r => r(_services)).ToList();

        _currentLease = lease;

        using var activeCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // Tracks which subscriptions have finished their Subscribe call, so HoldGroup can poll
        // IsRunning on only those during startup — a subscription still connecting hasn't
        // flipped IsRunning yet and would false-positive.
        var started = new ConcurrentBag<IMessageSubscription>();

        var startup   = Task.CompletedTask;
        var leaseLost = false;

        try {
            _log?.LogInformation("Group {Group}: starting {Count} subscription(s)", _group.GroupName, subscriptions.Count);

            startup = StartSubscriptions(subscriptions, started, intervals.MaxConsecutiveFailures, activeCts.Token);

            _group.MarkActive();

            GroupEnd end;
            try {
                end = await HoldGroup(startup, started, subscriptions, leaseProvider, intervals, ct).NoContext();
            } catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested) {
                // Startup failure — the group yields, same as a subscription exhausting its retries.
                _log?.LogWarning(e, "Group {Group} startup failed", _group.GroupName);
                end = GroupEnd.SubscriptionStopped;
            }

            switch (end) {
                case GroupEnd.LeaseLostDuringStartup:
                case GroupEnd.LeaseLost:
                    leaseLost = true;
                    _log?.LogWarning("Lost lease {Group}, stopping subscriptions", _group.GroupName);
                    return ActiveEnd.LeaseLost;

                case GroupEnd.SubscriptionStopped:
                    _log?.LogWarning("A subscription in group {Group} stopped; yielding the lease", _group.GroupName);
                    return ActiveEnd.CircuitBreakerOpen;

                default:
                    return ActiveEnd.LeaseLost;
            }
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            // Host shutdown — propagates to RunLoop after the finally tears down.
            throw;
        } finally {
            _group.MarkInactive();

            await Teardown(subscriptions, startup, activeCts, leaseLost, leaseProvider, intervals, removeHealthReports: true).NoContext();
        }
    }

    // Renews the lease from the moment it is acquired — including while the group is still coming up,
    // so a slow connect can't let the lease expire mid-startup — until the lease is lost, the host stops,
    // or a subscription stops on its own. During startup, polls IsRunning only on subscriptions whose
    // Subscribe has returned (tracked in <paramref name="started"/>); after startup, polls all. Tracks
    // the latest lease in _currentLease so teardown releases its current store token (e.g. a blob lease
    // id), even when this exits by throwing.
    async Task<GroupEnd> HoldGroup(
        Task                                startup,
        ConcurrentBag<IMessageSubscription> started,
        List<IMessageSubscription>          subscriptions,
        ILeaseProvider                      leaseProvider,
        SingleActiveIntervals               intervals,
        CancellationToken                   ct
    ) {
        // Renew while the group is still coming up, watching for a started subscription that stops:
        // one that drops mid-startup must stop the rest from starting, so the in-flight Subscribe is
        // cancelled via activeCts during teardown rather than left connecting.
        while (!startup.IsCompleted) {
            if (started.Any(s => !s.IsRunning)) return GroupEnd.SubscriptionStopped;

            if (!await RenewOnce(leaseProvider, intervals.RenewInterval, ct).NoContext())
                return GroupEnd.LeaseLostDuringStartup;
        }

        // A startup that failed must surface here — holding the lease with nothing running would strand
        // the group until the lease expires. The caller classifies it as a reason to yield.
        await startup.NoContext();

        // Poll IsRunning on all subscriptions until one stops or the lease is lost.
        while (true) {
            if (subscriptions.Any(s => !s.IsRunning)) return GroupEnd.SubscriptionStopped;

            if (!await RenewOnce(leaseProvider, intervals.RenewInterval, ct).NoContext())
                return GroupEnd.LeaseLost;
        }
    }

    // Tears the active phase down: cancel startup and let it finish (so StopSubscriptions doesn't race an
    // in-flight Subscribe), stop the subscriptions, then deal with the lease. The lease is released only
    // when it was already confirmed lost or the drain completed cleanly — a drain cut short by timeout or
    // lease loss leaves the lease to lapse, since releasing into a drain that may still be running would
    // let another instance start the same subscriptions mid-drain.
    async Task Teardown(List<IMessageSubscription> subscriptions, Task startup, CancellationTokenSource activeCts, bool leaseLost, ILeaseProvider leaseProvider, SingleActiveIntervals intervals, bool removeHealthReports) {
        await activeCts.CancelAsync().NoContext();

        try {
            await startup.NoContext();
        } catch (Exception) {
            // Surfaced by HoldGroup; here it only orders teardown after startup.
        }

        var releaseLease = leaseLost;

        if (leaseLost) {
            await StopSubscriptions(subscriptions, new CancellationToken(true)).NoContext();

            _log?.LogWarning("Lost lease {Group}; transport teardown may still be in progress", _group.GroupName);
        } else {
            var end = await StopWhileRenewing(subscriptions, leaseProvider, intervals).NoContext();

            releaseLease = end == DrainEnd.Drained;

            switch (end) {
                case DrainEnd.TimedOut:
                    _log?.LogWarning("Stop timeout exceeded for group {Group}; leaving the lease to lapse", _group.GroupName);
                    break;
                case DrainEnd.LeaseLost:
                    _log?.LogWarning("Lost lease {Group} during teardown; transport teardown may still be in progress", _group.GroupName);
                    break;
            }
        }

        if (removeHealthReports) RemoveHealthReports(subscriptions);

        if (releaseLease) await ReleaseLease(leaseProvider).NoContext();
    }

    enum GroupEnd { LeaseLostDuringStartup, LeaseLost, SubscriptionStopped }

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
            // A renewal error is not a confirmed loss — the lease may still be valid. The caller lets it
            // lapse rather than releasing, since the drain is being cut short either way.
            _log?.LogWarning(e, "Failed to renew lease {Group} during teardown", _group.GroupName);
            end = DrainEnd.LeaseLost;
        }

        // Anything but a clean drain cuts the wait short; the transport's own teardown budget carries the rest.
        if (end != DrainEnd.Drained) stopCts.Cancel();

        await stopping.NoContext();

        return end;
    }

    private async Task StartSubscriptions(List<IMessageSubscription> subscriptions, ConcurrentBag<IMessageSubscription> started, int maxConsecutiveFailures, CancellationToken ct) {
        foreach (var subscription in subscriptions) {
            try {
                // Propagate the group's MaxConsecutiveFailures to each subscription unless it already
                // has a non-default value (per-subscription override wins).
                if (subscription.MaxConsecutiveFailures == SubscriptionOptions.DefaultMaxConsecutiveFailures)
                    subscription.MaxConsecutiveFailures = maxConsecutiveFailures;

                await subscription.Subscribe(OnSubscribed, OnDropped, ct).NoContext();
                started.Add(subscription);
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

    // Every exit from the active phase clears health reports: the instance is either demoted cleanly
    // (lease lost, shutdown) or yielding to other replicas (circuit breaker).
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

    void OnDropped(string subscriptionId, DropReason dropReason, Exception? exception)
        => _health?.ReportUnhealthy(subscriptionId, exception);

    static async Task DelayQuietly(TimeSpan delay, CancellationToken ct) {
        try {
            await Task.Delay(delay, ct).NoContext();
        } catch (OperationCanceledException) {
            // Shutdown raced the delay; the loop condition handles it.
        }
    }
}
