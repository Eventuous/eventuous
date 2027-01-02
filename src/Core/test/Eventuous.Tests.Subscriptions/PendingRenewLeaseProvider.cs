// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.SingleActive;

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// A lease fake whose renewal response stays in flight until <see cref="CompleteRenewal"/>, with the fake
/// clock advanced on acquire — and optionally per renew — so lease-budget expiry can be scanned
/// deterministically instead of sleeping through it. The budget itself runs on real time, so it must
/// stay well above any scheduling delay under load.
/// </summary>
sealed class PendingRenewLeaseProvider(FakeTimeProvider timeProvider, TimeSpan acquisitionElapsed, TimeSpan renewalElapsed = default) : ILeaseProvider {
    readonly TaskCompletionSource<Lease?> _renewal = new(TaskCreationOptions.RunContinuationsAsynchronously);
    Lease? _lease;

    public TaskCompletionSource RenewStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public bool AcquireSucceeds = true;
    public bool DelayRenewals   = true;

    public bool BackendRenewed { get; private set; }
    public bool RenewalResponseCompleted => _renewal.Task.IsCompleted;
    public int  RenewCalls  { get; private set; }
    public int  ReleaseCalls;

    public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        if (!AcquireSucceeds) return new((Lease?)null);

        timeProvider.Advance(acquisitionElapsed);
        _lease = new Lease(leaseId, "token");

        return new(_lease);
    }

    public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
        RenewCalls++;
        BackendRenewed = true;

        if (!DelayRenewals) {
            timeProvider.Advance(renewalElapsed);
            return new(lease);
        }

        // The backend update succeeds, but its response remains in flight and ignores cancellation.
        RenewStarted.TrySetResult();

        return new(_renewal.Task);
    }

    public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        ReleaseCalls++;
        return default;
    }

    public void CompleteRenewal() => _renewal.TrySetResult(_lease);
}
