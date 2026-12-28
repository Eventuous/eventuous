// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.SingleActive;
using Microsoft.Extensions.Options;
using MongoDB.Bson.Serialization.Attributes;

namespace Eventuous.Projections.MongoDB;

/// <summary>
/// An <see cref="ILeaseProvider"/> over MongoDB: one document per lease id holding the token, expiry,
/// and the acquisition period that renew extends by. A missing document is inserted (the unique id
/// is atomic against concurrent creators); an expired one is taken over by a conditional update
/// whose filter is the compare-and-swap. Renew and release are conditional on the holder token.
/// </summary>
public class MongoLeaseProvider(IMongoDatabase database, MongoLeaseProviderOptions options) : ILeaseProvider {
    [PublicAPI]
    public MongoLeaseProvider(IMongoDatabase database) : this(database, new MongoLeaseProviderOptions()) { }

    [PublicAPI]
    public MongoLeaseProvider(IMongoDatabase database, IOptions<MongoLeaseProviderOptions> options) : this(database, options.Value) { }

    IMongoCollection<LeaseDocument> Leases { get; } = Ensure.NotNull(database).GetCollection<LeaseDocument>(options.CollectionName);

    public async ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        var token = Guid.NewGuid().ToString("N");
        var now   = DateTime.UtcNow;

        // Read first: the common case (already held) costs one call instead of a failed insert.
        var existing = await Leases.Find(x => x.Id == leaseId).FirstOrDefaultAsync(cancellationToken).NoContext();

        if (existing is null) return await TryInsert(leaseId, token, now, ttl, cancellationToken).NoContext();
        if (existing.ExpiresAt > now) return null;

        return await TryTakeover(leaseId, token, now, ttl, cancellationToken).NoContext();
    }

    // The unique _id makes concurrent inserts atomic; a duplicate key means someone else won the race.
    async ValueTask<Lease?> TryInsert(string leaseId, string token, DateTime now, TimeSpan ttl, CancellationToken cancellationToken) {
        try {
            await Leases.InsertOneAsync(new LeaseDocument(leaseId, token, now + ttl, ttl.Ticks), cancellationToken).NoContext();

            return new Lease(leaseId, token, now + ttl);
        } catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey) {
            return null;
        }
    }

    // The filter is the compare-and-swap: exactly one contender matches, because the winner's new
    // expiry puts the document out of the filter's reach.
    async ValueTask<Lease?> TryTakeover(string leaseId, string token, DateTime now, TimeSpan ttl, CancellationToken cancellationToken) {
        var taken = await Leases.UpdateOneAsync(
            Filter.And(Filter.Eq(x => x.Id, leaseId), Filter.Lte(x => x.ExpiresAt, now)),
            Update.Set(x => x.Token, token).Set(x => x.ExpiresAt, now + ttl).Set(x => x.DurationTicks, ttl.Ticks),
            cancellationToken: cancellationToken
        ).NoContext();

        return taken.MatchedCount == 1 ? new Lease(leaseId, token, now + ttl) : null;
    }

    public async ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
        var doc = await Leases.Find(x => x.Id == lease.Id).FirstOrDefaultAsync(cancellationToken).NoContext();

        if (doc is null || doc.Token != lease.Token) return null;

        // Renewing with no recorded period would extend by zero and hand the lease to a taker
        // immediately, so fail loudly instead.
        if (doc.DurationTicks <= 0)
            throw new InvalidOperationException($"Lease document '{lease.Id}' has no recorded acquisition period");

        var expiry = DateTime.UtcNow + TimeSpan.FromTicks(doc.DurationTicks);

        var renewed = await Leases.UpdateOneAsync(
            Filter.And(Filter.Eq(x => x.Id, lease.Id), Filter.Eq(x => x.Token, lease.Token)),
            Update.Set(x => x.ExpiresAt, expiry),
            cancellationToken: cancellationToken
        ).NoContext();

        return renewed.MatchedCount == 1 ? lease with { ExpiresAt = expiry } : null;
    }

    public async ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        await Leases.DeleteOneAsync(
            Filter.And(Filter.Eq(x => x.Id, lease.Id), Filter.Eq(x => x.Token, lease.Token)),
            cancellationToken
        ).NoContext();
    }

    static FilterDefinitionBuilder<LeaseDocument> Filter => Builders<LeaseDocument>.Filter;

    static UpdateDefinitionBuilder<LeaseDocument> Update => Builders<LeaseDocument>.Update;

    [BsonIgnoreExtraElements]
    public record LeaseDocument([property: BsonId] string Id, string Token, DateTime ExpiresAt, long DurationTicks);
}

/// <summary>
/// MongoDB lease provider options.
/// </summary>
[PublicAPI]
public record MongoLeaseProviderOptions {
    /// <summary>
    /// Collection for lease documents (one per lease id). Default is "lease".
    /// </summary>
    public string CollectionName { get; init; } = "lease";
}
