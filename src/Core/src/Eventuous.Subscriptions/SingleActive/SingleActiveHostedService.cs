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
/// Drives one single-active group: acquires the group lease, runs embedded subscriptions while holding and
/// renewing it, and tears them down on lease loss or shutdown. A holding instance never opens a transport
/// connection for the group's subscriptions.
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
    readonly TimeProvider _timeProvider;

    /// <summary>The group this service drives; also the lease id.</summary>
    public string GroupName => _group.GroupName;

    CancellationTokenSource? _stop;
    Task?                    _loop;

    public SingleActiveHostedService(
            SingleActiveGroup  group,
            IServiceProvider     services,
            ISubscriptionHealth? health        = null,
            ILoggerFactory?     loggerFactory = null
        ) : this(group, services, TimeProvider.System, health, loggerFactory) { }

    internal SingleActiveHostedService(
            SingleActiveGroup  group,
            IServiceProvider     services,
            TimeProvider         timeProvider,
            ISubscriptionHealth? health        = null,
            ILoggerFactory?     loggerFactory = null
        ) {
        _group        = group;
        _services     = services;
        _timeProvider = timeProvider;
        _health       = health;
        _log          = loggerFactory?.CreateLogger<SingleActiveHostedService>();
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
                var end = await RunIteration(leaseProvider, intervals, ct).NoContext();

                if (end == ActiveEnd.CircuitBreakerOpen) {
                    _log?.LogWarning(
                        "Circuit breaker open for group {Group}; cooling down for {Delay} before rejoining",
                        _group.GroupName, intervals.CircuitBreakerDelay
                    );
                    await DelayQuietly(intervals.CircuitBreakerDelay, ct).NoContext();
                }
            } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            } catch (Exception e) {
                _log?.LogError(e, "Single-active group {Group} failed, will retry", _group.GroupName);
            }

            if (!ct.IsCancellationRequested) await DelayQuietly(intervals.RetryInterval, ct).NoContext();
        }
    }

    async Task<ActiveEnd> RunIteration(ILeaseProvider leaseProvider, SingleActiveIntervals intervals, CancellationToken ct) {
        var heldLease = await HeldLease.Acquire(
            leaseProvider, _group.GroupName, intervals.LeaseDuration, intervals.RenewInterval, _timeProvider, _log, ct
        ).NoContext();

        if (heldLease is null) {
            _log?.LogDebug("Holding: lease {Group} is held by another instance", _group.GroupName);
            return ActiveEnd.Retry;
        }

        await using (heldLease.NoContext()) {
            if (heldLease.StopRequired) return ClassifyAcquisitionEnd(heldLease);

            using var activePhase = new ActivePhase(this, heldLease, intervals, ct);
            return await activePhase.Run().NoContext();
        }
    }

    ActiveEnd ClassifyAcquisitionEnd(HeldLease heldLease) {
        if (heldLease.RenewalFaulted) return ActiveEnd.CircuitBreakerOpen;

        _log?.LogWarning("Lease {Group} expired before activation", _group.GroupName);
        return ActiveEnd.Retry;
    }

    enum ActiveEnd { Retry, LeaseLost, CircuitBreakerOpen }

    enum DrainEnd { Drained, LeaseLost, TimedOut }

    ILeaseProvider? ResolveLeaseProvider() {
        if (_services is IKeyedServiceProvider keyed && keyed.GetKeyedService<ILeaseProvider>(_group.GroupName) is { } keyedStore) {
            return keyedStore;
        }

        return _services.GetService<ILeaseProvider>();
    }

    sealed class ActivePhase(
        SingleActiveHostedService host,
        HeldLease heldLease,
        SingleActiveIntervals intervals,
        CancellationToken cancellationToken
    ) : IDisposable {
        readonly List<IMessageSubscription> _subscriptions = host._group.Resolvers.Select(r => r(host._services)).ToList();
        readonly CancellationTokenSource _activeCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        // Tracks which subscriptions have finished their Subscribe call, so HoldGroup can poll
        // IsRunning on only those during startup — a subscription still connecting hasn't
        // flipped IsRunning yet and would false-positive.
        readonly ConcurrentBag<IMessageSubscription> _started = [];

        Task      _startup = Task.CompletedTask;
        GroupEnd? _groupEnd;

        async Task<ActiveEnd> HoldAndClassify() {
            GroupEnd end;
            try {
                end = await HoldGroup().NoContext();
            } catch (Exception e) when (e is not OperationCanceledException || !cancellationToken.IsCancellationRequested) {
                host._log?.LogWarning(e, "Group {Group} startup failed", host._group.GroupName);
                end = GroupEnd.SubscriptionStopped;
            }

            _groupEnd = end;

            switch (end) {
                case GroupEnd.LeaseLost:
                    host._log?.LogWarning("Lost lease {Group}, stopping subscriptions", host._group.GroupName);
                    return ActiveEnd.LeaseLost;

                case GroupEnd.LeaseDeadlineExpired:
                    host._log?.LogWarning(
                        "Lease {Group} renewal deadline expired without confirmed loss; stopping subscriptions", host._group.GroupName
                    );
                    return ActiveEnd.LeaseLost;

                case GroupEnd.SubscriptionStopped:
                    host._log?.LogWarning("A subscription in group {Group} stopped; yielding the lease", host._group.GroupName);
                    return ActiveEnd.CircuitBreakerOpen;

                default:
                    return ActiveEnd.LeaseLost;
            }
        }

        // Lease loss and host shutdown are terminal; the finally always tears down. Teardown determines whether
        // the lease is released or left to lapse.
        public async Task<ActiveEnd> Run() {
            try {
                host._log?.LogInformation("Group {Group}: starting {Count} subscription(s)", host._group.GroupName, _subscriptions.Count);

                _startup = StartSubscriptions();

                host._group.MarkActive();

                return await HoldAndClassify().NoContext();
            } catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) {
                throw;
            } finally {
                host._group.MarkInactive();

                await Teardown().NoContext();
            }
        }

        // HeldLease renews from acquisition so a slow connect cannot expire the lease mid-startup.
        // Poll subscription state on the previous renewal cadence and observe lease loss through its token.
        async Task<GroupEnd> HoldGroup() {
            using var holdCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, heldLease.StopToken);

            try {
                while (!_startup.IsCompleted) {
                    if (await PollSubscriptions(_started, holdCts.Token).NoContext() is { } end) return end;
                }

                // Surface failed startup rather than holding the lease with nothing running.
                await _startup.NoContext();

                if (heldLease.StopRequired) return ClassifyLeaseEnd();

                while (true) {
                    if (await PollSubscriptions(_subscriptions, holdCts.Token).NoContext() is { } end) return end;
                }
            } catch (OperationCanceledException) when (
                !cancellationToken.IsCancellationRequested && heldLease.StopRequired
            ) {
                return ClassifyLeaseEnd();
            }
        }

        async Task<GroupEnd?> PollSubscriptions(IEnumerable<IMessageSubscription> subscriptions, CancellationToken ct) {
            if (subscriptions.Any(s => !s.IsRunning)) return GroupEnd.SubscriptionStopped;
            if (heldLease.StopRequired) return ClassifyLeaseEnd();

            await Task.Delay(intervals.RenewInterval, ct).NoContext();
            return null;
        }

        GroupEnd ClassifyLeaseEnd() {
            // A provider exception is not confirmed loss; preserve it for Run's circuit-breaker path.
            heldLease.ThrowIfRenewalFailed();
            return heldLease.LeaseLossConfirmed ? GroupEnd.LeaseLost : GroupEnd.LeaseDeadlineExpired;
        }

        async Task<bool> StopAndDecideRelease() {
            if (_groupEnd == GroupEnd.LeaseLost) {
                await StopSubscriptions(new CancellationToken(true)).NoContext();

                host._log?.LogWarning("Lost lease {Group}; transport teardown may still be in progress", host._group.GroupName);
                return true;
            }

            var end = await Drain(_groupEnd == GroupEnd.LeaseDeadlineExpired).NoContext();

            ReportDrainEnd(end);
            return end == DrainEnd.Drained;
        }

        void ReportDrainEnd(DrainEnd end) {
            switch (end) {
                case DrainEnd.TimedOut:
                    host._log?.LogWarning("Stop timeout exceeded for group {Group}; leaving the lease to lapse", host._group.GroupName);
                    break;
                case DrainEnd.LeaseLost:
                    host._log?.LogWarning("Lost lease {Group} during teardown; transport teardown may still be in progress", host._group.GroupName);
                    break;
            }
        }

        // Tears the active phase down: cancel startup and let it finish (so StopSubscriptions doesn't race an
        // in-flight Subscribe), stop the subscriptions, then deal with the lease. The lease is released only
        // when it was already confirmed lost or the drain completed cleanly — a drain cut short by timeout or
        // lease loss leaves the lease to lapse, since releasing into a drain that may still be running would
        // let another instance start the same subscriptions mid-drain.
        async Task Teardown() {
            await _activeCts.CancelAsync().NoContext();

            try {
                await _startup.NoContext();
            } catch (Exception) {
                // Surfaced by HoldGroup; here it only orders teardown after startup.
            }

            var releaseLease = await StopAndDecideRelease().NoContext();

            RemoveHealthReports();

            if (releaseLease) await heldLease.ReleaseAsync().NoContext();
        }

        enum GroupEnd { LeaseLost, LeaseDeadlineExpired, SubscriptionStopped }

        async Task<DrainEnd> WaitForDrain(
            Task draining, CancellationTokenSource timeoutCts, CancellationToken waitToken, bool localRenewalTimeout
        ) {
            try {
                await draining.WaitAsync(waitToken).NoContext();
                return heldLease.StopRequired && !localRenewalTimeout ? DrainEnd.LeaseLost : DrainEnd.Drained;
            } catch (OperationCanceledException) when (timeoutCts.IsCancellationRequested) {
                return DrainEnd.TimedOut;
            } catch (OperationCanceledException) when (heldLease.StopRequired && !localRenewalTimeout) {
                return DrainEnd.LeaseLost;
            }
        }

        // HeldLease keeps renewing while an ordinary drain runs. A local renewal deadline has already stopped
        // renewal, so it must not cancel the drain wait; StopTimeout bounds that wait and only a clean drain
        // permits release. Confirmed loss and provider faults retain the existing StopToken interruption.
        async Task<DrainEnd> Drain(bool localRenewalTimeout) {
            using var drainCts   = new CancellationTokenSource();
            using var timeoutCts = new CancellationTokenSource(intervals.StopTimeout);
            using var waitCts    = CancellationTokenSource.CreateLinkedTokenSource(
                timeoutCts.Token, localRenewalTimeout ? CancellationToken.None : heldLease.StopToken
            );

            var draining = StopSubscriptions(drainCts.Token);
            var end      = await WaitForDrain(draining, timeoutCts, waitCts.Token, localRenewalTimeout).NoContext();

            if (end != DrainEnd.Drained) drainCts.Cancel();

            await draining.NoContext();

            return end;
        }

        async Task StartSubscriptions() {
            foreach (var subscription in _subscriptions) {
                try {
                    if (subscription.MaxConsecutiveFailures == SubscriptionOptions.DefaultMaxConsecutiveFailures)
                        subscription.MaxConsecutiveFailures = intervals.MaxConsecutiveFailures;

                    await subscription.Subscribe(OnSubscribed, OnDropped, _activeCts.Token).NoContext();
                    _started.Add(subscription);
                } catch (Exception e) {
                    // A Subscribe that throws never fires OnDropped, so without this the health endpoint
                    // keeps the previous state.
                    host._health?.ReportUnhealthy(subscription.SubscriptionId, e);
                    throw;
                }
            }
        }

        async Task StopSubscriptions(CancellationToken ct) {
            foreach (var subscription in _subscriptions) {
                try {
                    await subscription.Unsubscribe(_ => { }, ct).NoContext();
                } catch (Exception e) {
                    host._log?.LogWarning(e, "Failed to unsubscribe {SubscriptionId}", subscription.SubscriptionId);
                }
            }
        }

        // Every exit from the active phase clears health reports: the instance is either demoted cleanly
        // (lease lost, shutdown) or yielding to other replicas (circuit breaker).
        void RemoveHealthReports() {
            foreach (var subscription in _subscriptions) {
                host._health?.Remove(subscription.SubscriptionId);
            }
        }

        void OnSubscribed(string subscriptionId) => host._health?.ReportHealthy(subscriptionId);

        void OnDropped(string subscriptionId, DropReason dropReason, Exception? exception)
            => host._health?.ReportUnhealthy(subscriptionId, exception);

        public void Dispose() => _activeCts.Dispose();
    }

    static async Task DelayQuietly(TimeSpan delay, CancellationToken ct) {
        try {
            await Task.Delay(delay, ct).NoContext();
        } catch (OperationCanceledException) {
        }
    }
}
