// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.SingleActive;

/// <summary>
/// A held lease. <see cref="Token"/> identifies the holder and must be presented on renew and release.
/// The provider owns the expiry entirely — the holder never reads a deadline back, so client clock
/// skew cannot affect it. Maps to duration-based lease systems (Kubernetes leaseDurationSeconds,
/// Azure native blob leases) without impedance.
/// </summary>
[PublicAPI]
public record Lease(string Id, string Token);

/// <summary>
/// A store for group leases used by single-active subscriptions. Implementations must make
/// <see cref="TryAcquire"/> atomic: exactly one caller wins a given lease id at a time. Each store
/// records the acquisition period in its own storage; <see cref="Renew"/> extends by that period.
/// </summary>
[PublicAPI]
public interface ILeaseProvider {
    /// <summary>
    /// Tries to acquire the lease for <paramref name="leaseId"/> with the given time-to-live.
    /// Returns the lease when acquired, or null when the lease is currently held by someone else.
    /// </summary>
    ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken);

    /// <summary>
    /// Renews a held lease, extending its expiry by the period set at acquisition. Returns the renewed
    /// lease, or null when the lease was lost (expired and taken over, or released).
    /// </summary>
    ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken);

    /// <summary>
    /// Releases a held lease so another instance can acquire it immediately. Releasing a lease that is
    /// already gone is not an error.
    /// </summary>
    ValueTask Release(Lease lease, CancellationToken cancellationToken);
}
