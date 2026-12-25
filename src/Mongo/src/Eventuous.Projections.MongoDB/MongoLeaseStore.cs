// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Leasing;
using Microsoft.Extensions.Options;
using MongoDB.Bson.Serialization.Attributes;

namespace Eventuous.Projections.MongoDB;

/// <summary>
/// An <see cref="ILeaseStore"/> over MongoDB: one document per lease id holding the token and expiry.
/// Read-first acquire; insert when missing (the unique id is atomic), conditional update to take over
/// an expired document (the filter is the CAS). Renew and release are conditional on the holder token.
/// </summary>
public class MongoLeaseStore(IMongoDatabase database, MongoLeaseStoreOptions options) : ILeaseStore {
    [PublicAPI]
    public MongoLeaseStore(IMongoDatabase database) : this(database, new MongoLeaseStoreOptions()) { }

    [PublicAPI]
    public MongoLeaseStore(IMongoDatabase database, IOptions<MongoLeaseStoreOptions> options) : this(database, options.Value) { }

    IMongoCollection<LeaseDocument> Leases { get; } = Ensure.NotNull(database).GetCollection<LeaseDocument>(options.CollectionName);

    public async ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        var token = Guid.NewGuid().ToString("N");
        var now   = DateTime.UtcNow;

        // Read first: one call in the common holding case, instead of a failed insert plus a
        // no-op update. Acquires are rare, so the extra read on create is irrelevant.
        var existing = await Leases.Find(x => x.Id == leaseId).FirstOrDefaultAsync(cancellationToken).NoContext();

        if (existing is not null) {
            if (existing.ExpiresAt > now) return null; // Still held.

            // Expired: conditional takeover — the filter is the CAS, exactly one contender's
            // update matches (the winner's new expiry puts the document out of the filter's reach).
            var taken = await Leases.UpdateOneAsync(
                Filter.And(
                    Filter.Eq(x => x.Id, leaseId),
                    Filter.Lte(x => x.ExpiresAt, now)
                ),
                Update
                    .Set(x => x.Token, token)
                    .Set(x => x.ExpiresAt, now + ttl),
                cancellationToken: cancellationToken
            ).NoContext();

            return taken.MatchedCount == 1 ? new Lease(leaseId, token, now + ttl) : null;
        }

        // Missing: insert — the unique _id is atomic against concurrent creators. A duplicate-key
        // error means someone else created it first; retry on the next poll.
        try {
            await Leases.InsertOneAsync(new LeaseDocument(leaseId, token, now + ttl), cancellationToken: cancellationToken).NoContext();

            return new Lease(leaseId, token, now + ttl);
        } catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey) {
            return null;
        }
    }

    public async ValueTask<Lease?> Renew(Lease lease, TimeSpan ttl, CancellationToken cancellationToken) {
        var expiry = DateTime.UtcNow + ttl;

        var renewed = await Leases.UpdateOneAsync(
            Filter.And(
                Filter.Eq(x => x.Id, lease.Id),
                Filter.Eq(x => x.Token, lease.Token)
            ),
            Update.Set(x => x.ExpiresAt, expiry),
            cancellationToken: cancellationToken
        ).NoContext();

        return renewed.MatchedCount == 1 ? lease with { ExpiresAt = expiry } : null;
    }

    public async ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        await Leases.DeleteOneAsync(
            Filter.And(
                Filter.Eq(x => x.Id, lease.Id),
                Filter.Eq(x => x.Token, lease.Token)
            ),
            cancellationToken
        ).NoContext();
    }

    static FilterDefinitionBuilder<LeaseDocument> Filter => Builders<LeaseDocument>.Filter;

    static UpdateDefinitionBuilder<LeaseDocument> Update => Builders<LeaseDocument>.Update;

    [BsonIgnoreExtraElements]
    public record LeaseDocument([property: BsonId] string Id, string Token, DateTime ExpiresAt);
}

/// <summary>
/// MongoDB lease store options.
/// </summary>
[PublicAPI]
public record MongoLeaseStoreOptions {
    /// <summary>
    /// Collection for lease documents (one per lease id). Default is "lease".
    /// </summary>
    public string CollectionName { get; init; } = "lease";
}
