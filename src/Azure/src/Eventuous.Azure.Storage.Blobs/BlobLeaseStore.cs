// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Globalization;
using System.Text;
using Azure;
using Eventuous.Subscriptions.Leasing;

namespace Eventuous.Azure.Storage.Blobs;

/// <summary>
/// An <see cref="ILeaseStore"/> over Azure Blob Storage: one blob per lease, metadata holding the token
/// and expiry, ETag as the compare-and-swap token. Read-first acquire; expiries come from the Azure
/// <c>Date</c> response header (server time), so client clock skew can't cause an early takeover.
/// The container must exist.
/// </summary>
public class BlobLeaseStore : ILeaseStore {
    const string TokenMetadataKey   = "token";
    const string ExpiresMetadataKey = "expires";

    readonly BlobStore _store;
    readonly string   _blobPrefix;

    public BlobLeaseStore(BlobContainerClient container, string blobPrefix = "") {
        _store      = new(container);
        _blobPrefix = blobPrefix;
    }

    public BlobLeaseStore(BlobServiceClient serviceClient, string containerName, string blobPrefix = "")
        : this(serviceClient.GetBlobContainerClient(containerName), blobPrefix) { }

    public BlobLeaseStore(BlobServiceClient serviceClient, BlobLeaseStoreOptions options)
        : this(serviceClient, options.ContainerName, options.BlobPrefix) { }

    public async ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        var blobName = BlobName(leaseId);
        var token    = Guid.NewGuid().ToString("N");

        // Read first: one call tells us whether the lease exists and yields the server clock even when
        // it doesn't (the 404 response carries the Date header), so every expiry below is skew-free.
        var props = await _store.ReadPropertiesAsync(blobName, cancellationToken).NoContext();

        if (props.Exists) {
            if (ReadExpiry(props.Metadata) is { } expires && expires > props.ServerTime) return null; // Still held.

            // Expired: conditional takeover — IfMatch is the CAS, exactly one contender wins.
            var takeover = await _store.TryWriteAsync(
                blobName, Content(token), NewMetadata(token, props.ServerTime, ttl), props.ETag, cancellationToken
            ).NoContext();

            return takeover.Success
                ? new Lease(leaseId, token, takeover.ServerTime + ttl) { State = new LeaseState(takeover.ETag) }
                : null;
        }

        // Missing: create with IfNoneMatch — atomic against concurrent creators. A lost race means
        // someone else created it first; retry on the next poll.
        var created = await _store.TryWriteAsync(
            blobName, Content(token), NewMetadata(token, props.ServerTime, ttl), etag: null, cancellationToken
        ).NoContext();

        return created.Success
            ? new Lease(leaseId, token, created.ServerTime + ttl) { State = new LeaseState(created.ETag) }
            : null;
    }

    public async ValueTask<Lease?> Renew(Lease lease, TimeSpan ttl, CancellationToken cancellationToken) {
        var blobName = BlobName(lease.Id);

        // Read first: the server time from the response drives the new expiry, keeping the lease
        // skew-free. The conditional metadata write below is the CAS — a stale ETag means lost.
        var props = await _store.ReadPropertiesAsync(blobName, cancellationToken).NoContext();

        if (!props.Exists) return null;

        if (!props.Metadata.TryGetValue(TokenMetadataKey, out var holder) || holder != lease.Token) return null;

        var renewed = await _store.TryUpdateMetadataAsync(
            blobName, NewMetadata(lease.Token, props.ServerTime, ttl), props.ETag, cancellationToken
        ).NoContext();

        return renewed.Success
            ? lease with { ExpiresAt = renewed.ServerTime + ttl, State = new LeaseState(renewed.ETag) }
            : null;
    }

    public async ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        var state = lease.State as LeaseState ?? throw new InvalidOperationException("Lease is missing its blob state");

        await _store.TryDeleteAsync(BlobName(lease.Id), state.ETag, cancellationToken).NoContext();
    }

    string BlobName(string leaseId) => _blobPrefix + leaseId;

    static byte[] Content(string token) => Encoding.UTF8.GetBytes(token);

    static Dictionary<string, string> NewMetadata(string token, DateTimeOffset serverTime, TimeSpan ttl)
        => new() {
            [TokenMetadataKey]   = token,
            [ExpiresMetadataKey] = FormatExpiry(serverTime + ttl)
        };

    static string FormatExpiry(DateTimeOffset expiry) => expiry.ToString("O", CultureInfo.InvariantCulture);

    static DateTimeOffset? ReadExpiry(IDictionary<string, string> metadata)
        => metadata.TryGetValue(ExpiresMetadataKey, out var value)
           && DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var expiry)
            ? expiry
            : null;

    /// <summary>The current ETag of the lease blob, carried on the lease between calls.</summary>
    sealed record LeaseState(ETag ETag);
}
