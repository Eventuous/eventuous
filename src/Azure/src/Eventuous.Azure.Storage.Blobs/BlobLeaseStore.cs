// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Eventuous.Subscriptions.Leasing;

namespace Eventuous.Azure.Storage.Blobs;

/// <summary>
/// An <see cref="ILeaseStore"/> over Azure Blob Storage's native blob leases: one blob per lease,
/// the lease ID as the holder token. The server owns mutual exclusion and the expiry, so the
/// returned deadline is the acquire/renew response's server time (<c>Date</c> header) plus the
/// duration the server actually started the clock with — there is no second timestamp that can
/// disagree with the stored one, and client clock skew can't cause an early takeover.
/// Native fixed leases only allow 15–60 s, so ttl is clamped into that range, and renew resets the
/// clock to the original duration (a different ttl on renew cannot be honored natively).
/// The container must exist.
/// </summary>
public class BlobLeaseStore : ILeaseStore {
    const int MinLeaseSeconds = 15;
    const int MaxLeaseSeconds = 60;

    readonly BlobContainerClient _container;
    readonly string              _blobPrefix;

    public BlobLeaseStore(BlobContainerClient container, string blobPrefix = "") {
        _container  = container;
        _blobPrefix = blobPrefix;
    }

    public BlobLeaseStore(BlobServiceClient serviceClient, string containerName, string blobPrefix = "")
        : this(serviceClient.GetBlobContainerClient(containerName), blobPrefix) { }

    public BlobLeaseStore(BlobServiceClient serviceClient, BlobLeaseStoreOptions options)
        : this(serviceClient, options.ContainerName, options.BlobPrefix) { }

    public async ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        var token    = Guid.NewGuid().ToString("N");
        var duration = Clamp(ttl);
        var blob     = _container.GetBlobClient(BlobName(leaseId));

        try {
            return await Acquire(leaseId, blob, token, duration, cancellationToken).NoContext();
        } catch (RequestFailedException ex) when (BlobStore.IsNotFound(ex)) {
            // No lease blob yet: create it empty (If-None-Match, so concurrent creators race
            // losslessly), then acquire. The acquire decides the winner; a 409 there means
            // someone else holds it.
            try {
                await blob.UploadAsync(Stream.Null, new BlobUploadOptions {
                    Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
                }, cancellationToken).NoContext();
            } catch (RequestFailedException createEx) when (BlobStore.IsConcurrencyConflict(createEx)) { }

            try {
                return await Acquire(leaseId, blob, token, duration, cancellationToken).NoContext();
            } catch (RequestFailedException acquireEx) when (IsLeaseConflict(acquireEx) || BlobStore.IsNotFound(acquireEx)) {
                return null;
            }
        } catch (RequestFailedException ex) when (IsLeaseConflict(ex)) {
            return null; // 409 LeaseAlreadyPresent: still held by someone else.
        }
    }

    public async ValueTask<Lease?> Renew(Lease lease, TimeSpan ttl, CancellationToken cancellationToken) {
        var state = lease.State as LeaseState ?? throw new InvalidOperationException("Lease is missing its blob lease state");
        var blob  = _container.GetBlobClient(BlobName(lease.Id));

        // The ttl argument cannot be honored natively: renew resets the clock to the original
        // fixed duration, so the deadline below uses that duration, not ttl.
        _ = ttl;

        try {
            var response = await blob.GetBlobLeaseClient(state.LeaseId).RenewAsync(cancellationToken: cancellationToken).NoContext();

            return lease with {
                ExpiresAt = BlobStore.ServerTime(response.GetRawResponse()) + state.Duration,
                State     = new LeaseState(response.Value.LeaseId, state.Duration)
            };
        } catch (RequestFailedException ex) when (IsLeaseConflict(ex) || BlobStore.IsNotFound(ex)) {
            return null; // Lost: taken over, broken, released, or the blob is gone.
        }
    }

    public async ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        var state = lease.State as LeaseState ?? throw new InvalidOperationException("Lease is missing its blob lease state");

        try {
            await _container.GetBlobClient(BlobName(lease.Id)).GetBlobLeaseClient(state.LeaseId).ReleaseAsync(cancellationToken: cancellationToken).NoContext();
        } catch (RequestFailedException ex) when (IsLeaseConflict(ex) || BlobStore.IsNotFound(ex)) {
            // Already released or taken over — releasing a gone lease is not an error.
        }
    }

    static async Task<Lease> Acquire(string leaseId, BlobClient blob, string token, TimeSpan duration, CancellationToken cancellationToken) {
        var response = await blob.GetBlobLeaseClient(token).AcquireAsync(duration, cancellationToken: cancellationToken).NoContext();

        return new Lease(leaseId, response.Value.LeaseId, BlobStore.ServerTime(response.GetRawResponse()) + duration) {
            State = new LeaseState(response.Value.LeaseId, duration)
        };
    }

    // Native fixed-duration leases only exist in the 15–60 s range.
    static TimeSpan Clamp(TimeSpan ttl) => TimeSpan.FromSeconds(Math.Clamp(ttl.TotalSeconds, MinLeaseSeconds, MaxLeaseSeconds));

    static bool IsLeaseConflict(RequestFailedException ex) => ex.Status == 409;

    string BlobName(string leaseId) => _blobPrefix + leaseId;

    /// <summary>The server-side lease ID (the holder token) and the fixed duration it runs with.</summary>
    sealed record LeaseState(string LeaseId, TimeSpan Duration);
}
