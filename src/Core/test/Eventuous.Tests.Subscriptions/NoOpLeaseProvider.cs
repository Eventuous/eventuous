// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.SingleActive;

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// Test-only always-acquire store. Production never falls back to one — a group with no lease provider
/// configured fails at startup, since silently acquiring everywhere would defeat single-active.
/// </summary>
sealed class NoOpLeaseProvider : ILeaseProvider {
    public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken)
        => new(new Lease(leaseId, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow + ttl));

    public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken)
        => new(lease);

    public ValueTask Release(Lease lease, CancellationToken cancellationToken) => default;
}
