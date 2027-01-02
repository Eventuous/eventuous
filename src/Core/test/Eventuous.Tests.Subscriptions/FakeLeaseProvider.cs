// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using Eventuous.Subscriptions.SingleActive;

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// The basic lease fake: knobs for acquire and renew outcomes, call counters, and timestamps recorded
/// on the caller's thread so cooldown assertions don't depend on test-thread scheduling. Renew rotates
/// the token, so a release can be asserted to use the latest renewed lease.
/// </summary>
sealed class FakeLeaseProvider : ILeaseProvider {
    public bool       AcquireSucceeds = true;
    public bool       RenewSucceeds   = true;
    public Exception? RenewException;

    public int     AcquireCalls;
    public int     RenewCalls;
    public int     ReleaseCalls;
    public string? ReleasedToken;

    public ConcurrentQueue<DateTimeOffset> AcquireTimes { get; } = new();
    public ConcurrentQueue<DateTimeOffset> ReleaseTimes { get; } = new();

    public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        AcquireTimes.Enqueue(DateTimeOffset.UtcNow);
        AcquireCalls++;

        return new(AcquireSucceeds ? new Lease(leaseId, $"token-{AcquireCalls}") : null);
    }

    public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
        RenewCalls++;
        if (RenewException is not null) throw RenewException;
        if (!RenewSucceeds) return new((Lease?)null);

        return new(lease with { Token = $"token-{RenewCalls}" });
    }

    public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        ReleaseTimes.Enqueue(DateTimeOffset.UtcNow);
        ReleaseCalls++;
        ReleasedToken = lease.Token;

        return default;
    }
}
