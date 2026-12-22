// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.Leasing;

/// <summary>
/// A held lease. <see cref="Token"/> identifies the holder and must be presented on renew and release;
/// <see cref="State"/> carries opaque store-specific data (such as an ETag) between calls.
/// </summary>
[PublicAPI]
public record Lease(string Id, string Token, DateTimeOffset ExpiresAt) {
    public object? State { get; init; }
}

/// <summary>
/// A store for group leases used by active-passive subscriptions. Implementations must make
/// <see cref="TryAcquire"/> atomic: exactly one caller wins a given lease id at a time.
/// </summary>
[PublicAPI]
public interface ILeaseStore {
    /// <summary>
    /// Tries to acquire the lease for <paramref name="leaseId"/> with the given time-to-live.
    /// Returns the lease when acquired, or null when the lease is currently held by someone else.
    /// </summary>
    ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken);

    /// <summary>
    /// Renews a held lease, extending its expiry by <paramref name="ttl"/>. Returns the renewed lease,
    /// or null when the lease was lost (expired and taken over, or released).
    /// </summary>
    ValueTask<Lease?> Renew(Lease lease, TimeSpan ttl, CancellationToken cancellationToken);

    /// <summary>
    /// Releases a held lease so another instance can acquire it immediately. Releasing a lease that is
    /// already gone is not an error.
    /// </summary>
    ValueTask Release(Lease lease, CancellationToken cancellationToken);
}
