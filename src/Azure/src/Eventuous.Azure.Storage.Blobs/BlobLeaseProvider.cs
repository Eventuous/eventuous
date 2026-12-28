// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using Azure;
using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Eventuous.Subscriptions.SingleActive;

namespace Eventuous.Azure.Storage.Blobs;

/// <summary>
/// An <see cref="ILeaseProvider"/> over Azure Blob Storage's native blob leases: one blob per lease,
/// the native lease id as the holder token. The server owns mutual exclusion and the expiry, so
/// client clock skew cannot cause an early takeover; deadlines come from the response's server
/// time (<c>Date</c> header) plus the acquisition period, which is recorded in the blob content at
/// acquire and read back at renew. Native fixed leases only exist in the 15–60 s range, so the ttl
/// is clamped into it. The container must exist.
/// </summary>
public class BlobLeaseProvider : ILeaseProvider {
    const int MinLeaseSeconds = 15;
    const int MaxLeaseSeconds = 60;

    readonly BlobContainerClient _container;
    readonly string              _blobPrefix;

    public BlobLeaseProvider(BlobContainerClient container, string blobPrefix = "") {
        _container  = container;
        _blobPrefix = blobPrefix;
    }

    public BlobLeaseProvider(BlobServiceClient serviceClient, string containerName, string blobPrefix = "")
        : this(serviceClient.GetBlobContainerClient(containerName), blobPrefix) { }

    public BlobLeaseProvider(BlobServiceClient serviceClient, BlobLeaseProviderOptions options)
        : this(serviceClient, options.ContainerName, options.BlobPrefix) { }

    public async ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        var blob     = _container.GetBlobClient(BlobName(leaseId));
        var token    = Guid.NewGuid().ToString("N");
        var duration = Clamp(ttl);

        try {
            return await Acquire(blob, leaseId, token, duration, cancellationToken).NoContext();
        } catch (RequestFailedException ex) when (IsLeaseConflict(ex)) {
            return null;
        } catch (RequestFailedException ex) when (BlobStore.IsNotFound(ex)) {
            // No blob yet: create it, then retry the acquire below.
            await CreateBlob(blob, cancellationToken).NoContext();
        }

        try {
            return await Acquire(blob, leaseId, token, duration, cancellationToken).NoContext();
        } catch (RequestFailedException ex) when (IsLeaseConflict(ex) || BlobStore.IsNotFound(ex)) {
            return null;
        }
    }

    public async ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
        var blob = _container.GetBlobClient(BlobName(lease.Id));

        try {
            var duration = ReadDuration((await blob.DownloadContentAsync(cancellationToken).NoContext()).Value.Content);
            var response = await blob.GetBlobLeaseClient(lease.Token).RenewAsync(cancellationToken: cancellationToken).NoContext();

            return lease with { ExpiresAt = BlobStore.ServerTime(response.GetRawResponse()) + duration };
        } catch (RequestFailedException ex) when (IsLeaseConflict(ex) || BlobStore.IsNotFound(ex)) {
            return null;
        }
    }

    public async ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        try {
            await _container.GetBlobClient(BlobName(lease.Id)).GetBlobLeaseClient(lease.Token).ReleaseAsync(cancellationToken: cancellationToken).NoContext();
        } catch (RequestFailedException ex) when (IsLeaseConflict(ex) || BlobStore.IsNotFound(ex)) {
            // Releasing a lease that is already gone is not an error.
        }
    }

    // A conflict means someone else won the create race. LeaseIdMissing covers the case where
    // the winner already holds a native lease — newer Azurite checks the lease before If-None-Match.
    async Task CreateBlob(BlobClient blob, CancellationToken cancellationToken) {
        try {
            await blob.UploadAsync(Stream.Null, new BlobUploadOptions {
                Conditions = new BlobRequestConditions { IfNoneMatch = ETag.All }
            }, cancellationToken).NoContext();
        } catch (RequestFailedException ex) when (BlobStore.IsConcurrencyConflict(ex) || IsLeaseIdMissing(ex)) { }
    }

    static bool IsLeaseIdMissing(RequestFailedException ex)
        => ex.Status == 412 && ex.ErrorCode == BlobErrorCode.LeaseIdMissing.ToString();

    static async Task<Lease> Acquire(BlobClient blob, string leaseId, string token, TimeSpan duration, CancellationToken cancellationToken) {
        var response = await blob.GetBlobLeaseClient(token).AcquireAsync(duration, cancellationToken: cancellationToken).NoContext();

        await RecordPeriod(blob, token, duration, cancellationToken).NoContext();

        return new Lease(leaseId, response.Value.LeaseId, BlobStore.ServerTime(response.GetRawResponse()) + duration);
    }

    // Renew reads the period back from the content to compute the deadline, so a lease whose period
    // was never recorded would renew for an unknown duration; a failed write therefore releases the
    // lease best-effort instead of leaving it held.
    static async Task RecordPeriod(BlobClient blob, string token, TimeSpan duration, CancellationToken cancellationToken) {
        try {
            await blob.UploadAsync(
                BinaryData.FromString(duration.Ticks.ToString(CultureInfo.InvariantCulture)),
                new BlobUploadOptions { Conditions = new BlobRequestConditions { LeaseId = token } },
                cancellationToken
            ).NoContext();
        } catch (Exception) {
            try {
                await blob.GetBlobLeaseClient(token).ReleaseAsync(cancellationToken: CancellationToken.None).NoContext();
            } catch {
                // The lease expires on its own if the release fails too.
            }

            throw;
        }
    }

    static TimeSpan Clamp(TimeSpan ttl) => TimeSpan.FromSeconds(Math.Clamp(ttl.TotalSeconds, MinLeaseSeconds, MaxLeaseSeconds));

    static bool IsLeaseConflict(RequestFailedException ex) => ex.Status == 409;

    string BlobName(string leaseId) => _blobPrefix + leaseId;

    // Ticks round-trip exactly through the invariant-culture string content.
    static TimeSpan ReadDuration(BinaryData content) {
        if (!long.TryParse(content.ToString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var ticks))
            throw new InvalidOperationException("Lease blob content does not contain a valid acquisition period");

        return TimeSpan.FromTicks(ticks);
    }
}
