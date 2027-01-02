// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Runtime.ExceptionServices;
using Microsoft.Extensions.Logging;

namespace Eventuous.Subscriptions.SingleActive;

/// <summary>
/// Owns one acquired lease and renews it in the background. <see cref="StopToken"/> is cancelled
/// when the holder must stop because renewal ended abnormally. Disposal stops renewal without releasing
/// the lease, so an incomplete operation can leave the lease to lapse; call <see cref="ReleaseAsync"/>
/// when the lease should be released.
/// </summary>
[PublicAPI]
public sealed class HeldLease : IAsyncDisposable {
    readonly ILeaseProvider _leaseProvider;
    readonly string         _leaseId;
    readonly TimeSpan       _leaseDuration;
    readonly TimeSpan       _renewInterval;
    readonly TimeProvider   _timeProvider;
    readonly ILogger?       _log;

    readonly CancellationTokenSource _renewalCts   = new();
    readonly CancellationTokenSource _leaseLostCts = new();

    readonly TaskCompletionSource _renewalStopped = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _released       = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _disposed       = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly Task                 _renewalTask;

    Lease _currentLease;
    long  _validFromTimestamp;

    int _stopRenewalSignaled;
    int _releaseSignaled;
    int _disposeSignaled;

    HeldLease(
        ILeaseProvider leaseProvider,
        string         leaseId,
        Lease          lease,
        long           acquiredAtTimestamp,
        TimeSpan       leaseDuration,
        TimeSpan       renewInterval,
        TimeProvider   timeProvider,
        ILogger?       log
    ) {
        _leaseProvider      = leaseProvider;
        _leaseId            = leaseId;
        _currentLease       = lease;
        _validFromTimestamp = acquiredAtTimestamp;
        _leaseDuration      = leaseDuration;
        _renewInterval      = renewInterval;
        _timeProvider       = timeProvider;
        _log                = log;

        StopToken = _leaseLostCts.Token;

        if (IsExpired) {
            _leaseLostCts.Cancel();
            _renewalTask = Task.CompletedTask;
        }
        else {
            _renewalTask = Task.Run(RenewLoop, CancellationToken.None);
        }
    }

    /// <summary>
    /// Acquires a lease and starts renewing it in the background. Returns null when the lease is held elsewhere.
    /// </summary>
    public static async ValueTask<HeldLease?> Acquire(
        ILeaseProvider    leaseProvider,
        string            leaseId,
        TimeSpan          leaseDuration,
        TimeSpan          renewInterval,
        TimeProvider?     timeProvider       = null,
        ILogger?          log                = null,
        CancellationToken cancellationToken = default
    ) {
        leaseProvider = Ensure.NotNull(leaseProvider);
        leaseId       = Ensure.NotEmptyString(leaseId);
        timeProvider ??= TimeProvider.System;

        if (leaseDuration <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(nameof(leaseDuration));
        if (renewInterval <= TimeSpan.Zero || renewInterval >= leaseDuration) {
            throw new ArgumentOutOfRangeException(nameof(renewInterval));
        }

        var acquiredAtTimestamp = timeProvider.GetTimestamp();
        var lease = await leaseProvider.TryAcquire(leaseId, leaseDuration, cancellationToken).NoContext();

        if (lease is null) return null;

        return new HeldLease(
            leaseProvider, leaseId, lease, acquiredAtTimestamp, leaseDuration, renewInterval, timeProvider, log
        );
    }

    /// <summary>
    /// A token that is cancelled when the holder must stop because renewal ended abnormally, including
    /// confirmed lease loss, local lease-budget expiry, and renewal exceptions. Registration is valid
    /// until <see cref="DisposeAsync"/> completes.
    /// </summary>
    public CancellationToken StopToken { get; }

    /// <summary>Gets whether the holder must stop because renewal ended abnormally.</summary>
    public bool StopRequired => StopToken.IsCancellationRequested;

    /// <summary>Gets whether background renewal ended because the provider threw an exception.</summary>
    public bool RenewalFaulted => RenewalError is not null;

    internal bool LeaseLossConfirmed { get; private set; }

    internal Exception? RenewalError { get; private set; }

    internal void ThrowIfRenewalFailed() {
        if (RenewalError is { } error) ExceptionDispatchInfo.Capture(error).Throw();
    }

    /// <summary>
    /// Stops background renewal and releases the current lease. Concurrent callers share one release.
    /// Release remains valid after disposal.
    /// </summary>
    public ValueTask ReleaseAsync() {
        if (Interlocked.Exchange(ref _releaseSignaled, 1) == 0) _ = ReleaseCore();

        return new(_released.Task);
    }

    /// <summary>Stops background renewal without releasing the lease, leaving it to lapse.</summary>
    public ValueTask DisposeAsync() {
        if (Interlocked.Exchange(ref _disposeSignaled, 1) == 0) _ = DisposeCore();

        return new(_disposed.Task);
    }

    async Task RenewLoop() {
        try {
            while (!_renewalCts.IsCancellationRequested) {
                if (await TryRenewWithinBudget(_renewalCts.Token).NoContext()) continue;

                await _leaseLostCts.CancelAsync().NoThrow();
                return;
            }
        } catch (OperationCanceledException) when (_renewalCts.IsCancellationRequested) {
            // Release or disposal stopped renewal without reporting lease loss.
        } catch (Exception e) {
            RenewalError = e;
            _log?.LogWarning(e, "Failed to renew lease {Group}", _leaseId);
            await _leaseLostCts.CancelAsync().NoThrow();
        }
    }

    // One renew cycle bounded by the remaining lease budget. A provider that ignores cancellation
    // cannot keep the caller waiting, and a response received after the deadline is not accepted.
    async Task<bool> TryRenewWithinBudget(CancellationToken ct) {
        var remainingBudget = RemainingBudget;
        if (remainingBudget <= TimeSpan.Zero) return false;

        using var renewalBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        renewalBudgetCts.CancelAfter(remainingBudget);

        try {
            await Task.Delay(_renewInterval, renewalBudgetCts.Token).NoContext();
            ct.ThrowIfCancellationRequested();

            var renewalStartedAt = _timeProvider.GetTimestamp();
            var renewalRequest = _leaseProvider.Renew(_currentLease, renewalBudgetCts.Token).AsTask();

            // The deadline can abandon the provider task; observe a fault that arrives later.
            _ = renewalRequest.ContinueWith(static task => { _ = task.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

            var renewedLease = await renewalRequest.WaitAsync(renewalBudgetCts.Token).NoContext();
            ct.ThrowIfCancellationRequested();

            if (renewalBudgetCts.IsCancellationRequested || IsExpired) return false;

            if (renewedLease is null) {
                LeaseLossConfirmed = true;
                return false;
            }

            return TryExtend(renewedLease, renewalStartedAt);
        } catch (OperationCanceledException) when (ct.IsCancellationRequested) {
            throw;
        } catch (OperationCanceledException) when (renewalBudgetCts.IsCancellationRequested || IsExpired) {
            return false;
        } catch (Exception) when (!ct.IsCancellationRequested && IsExpired) {
            return false;
        }
    }

    ValueTask StopRenewal() {
        if (Interlocked.Exchange(ref _stopRenewalSignaled, 1) == 0) _ = StopRenewalCore();

        return new(_renewalStopped.Task);
    }

    async Task StopRenewalCore() {
        try {
            await _renewalCts.CancelAsync().NoThrow();
            await _renewalTask.NoThrow();
            _renewalStopped.TrySetResult();
        } catch (Exception e) {
            _renewalStopped.TrySetException(e);
        }
    }

    async Task ReleaseCore() {
        try {
            await StopRenewal().NoContext();

            try {
                await _leaseProvider.Release(_currentLease, CancellationToken.None).NoContext();
            } catch (Exception e) {
                _log?.LogWarning(e, "Failed to release lease {Group}", _leaseId);
            }

            _released.TrySetResult();
        } catch (Exception e) {
            _released.TrySetException(e);
        }
    }

    async Task DisposeCore() {
        try {
            await StopRenewal().NoContext();

            _renewalCts.Dispose();
            _leaseLostCts.Dispose();

            _disposed.TrySetResult();
        } catch (Exception e) {
            _disposed.TrySetException(e);
        }
    }

    TimeSpan RemainingBudget => _leaseDuration - _timeProvider.GetElapsedTime(_validFromTimestamp);
    bool     IsExpired       => HasExpiredSince(_validFromTimestamp);

    bool TryExtend(Lease renewedLease, long renewalStartedAt) {
        if (IsExpired || HasExpiredSince(renewalStartedAt)) return false;

        _currentLease       = renewedLease;
        _validFromTimestamp = renewalStartedAt;
        return true;
    }

    bool HasExpiredSince(long fromTimestamp) => _timeProvider.GetElapsedTime(fromTimestamp) >= _leaseDuration;
}
