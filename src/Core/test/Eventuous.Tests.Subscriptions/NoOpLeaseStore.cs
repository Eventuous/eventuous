// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Leasing;

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// Test-only always-acquire store. Production never falls back to one — a group with no lease store
/// configured fails at startup, since silently acquiring everywhere would defeat active-passive.
/// </summary>
sealed class NoOpLeaseStore : ILeaseStore {
    public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken)
        => new(new Lease(leaseId, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow + ttl));

    public ValueTask<Lease?> Renew(Lease lease, TimeSpan ttl, CancellationToken cancellationToken)
        => new(lease with { ExpiresAt = DateTimeOffset.UtcNow + ttl });

    public ValueTask Release(Lease lease, CancellationToken cancellationToken) => default;
}
