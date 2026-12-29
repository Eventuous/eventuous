// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.SingleActive;
using Microsoft.Extensions.Options;
using MongoDB.Bson;
using MongoDB.Bson.Serialization;
using MongoDB.Bson.Serialization.Attributes;

namespace Eventuous.Projections.MongoDB;

/// <summary>
/// An <see cref="ILeaseProvider"/> over MongoDB: one document per lease id holding the token, the
/// server timestamp of the last acquire or renew, and the acquisition period in milliseconds.
/// All expiry arithmetic runs server-side — <c>$$NOW</c> for comparisons, <c>$currentDate</c> for
/// writes — so client clock skew cannot cause an early takeover. Acquire tries a conditional
/// takeover first (the expiry filter is the compare-and-swap), then an insert upsert whose filter
/// can never match a real document; a duplicate _id there means the lease is held. Renew and
/// release are conditional on the holder token.
/// </summary>
public class MongoLeaseProvider(IMongoDatabase database, MongoLeaseProviderOptions options) : ILeaseProvider {
    [PublicAPI]
    public MongoLeaseProvider(IMongoDatabase database) : this(database, new MongoLeaseProviderOptions()) { }

    [PublicAPI]
    public MongoLeaseProvider(IMongoDatabase database, IOptions<MongoLeaseProviderOptions> options) : this(database, options.Value) { }

    IMongoCollection<LeaseDocument> Leases { get; } = Ensure.NotNull(database).GetCollection<LeaseDocument>(options.CollectionName);

    public async ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        var token          = Guid.NewGuid().ToString("N");
        var durationMillis = (long)ttl.TotalMilliseconds;

        // Takeover: the $expr filter matches only an expired document, evaluated against the server
        // clock. MongoDB re-checks the predicate under the write lock, so exactly one contender wins.
        var taken = await Leases.UpdateOneAsync(
            Filter.And(Filter.Eq(x => x.Id, leaseId), Expired()),
            Update.Combine(
                Update.Set(x => x.Token, token),
                Update.Set(x => x.DurationMillis, durationMillis),
                Update.CurrentDate(x => x.LastRenewedAt)
            ),
            cancellationToken: cancellationToken
        ).NoContext();

        if (taken.MatchedCount == 1) return new Lease(leaseId, token);

        // Insert: $expr is rejected in upsert filters, so the filter uses Token $exists: false — no
        // real lease document lacks a token, so this never matches one. The upsert only ever inserts,
        // stamped with server time via $currentDate. A duplicate _id means the lease is held.
        try {
            await Leases.UpdateOneAsync(
                Filter.And(Filter.Eq(x => x.Id, leaseId), Filter.Exists(x => x.Token, false)),
                Update.Combine(
                    Update.Set(x => x.Token, token),
                    Update.Set(x => x.DurationMillis, durationMillis),
                    Update.CurrentDate(x => x.LastRenewedAt)
                ),
                new UpdateOptions { IsUpsert = true },
                cancellationToken
            ).NoContext();

            return new Lease(leaseId, token);
        } catch (MongoWriteException e) when (e.WriteError?.Category == ServerErrorCategory.DuplicateKey) {
            return null;
        }
    }

    public async ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
        var renewed = await Leases.UpdateOneAsync(
            Filter.And(Filter.Eq(x => x.Id, lease.Id), Filter.Eq(x => x.Token, lease.Token)),
            Update.CurrentDate(x => x.LastRenewedAt),
            cancellationToken: cancellationToken
        ).NoContext();

        return renewed.MatchedCount == 1 ? lease : null;
    }

    public async ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        await Leases.DeleteOneAsync(
            Filter.And(Filter.Eq(x => x.Id, lease.Id), Filter.Eq(x => x.Token, lease.Token)),
            cancellationToken
        ).NoContext();
    }

    // Server-side expiry check: LastRenewedAt + DurationMillis <= $$NOW. A document missing either
    // field (old schema) evaluates to null, which sorts below any date — treated as expired, so old
    // documents are immediately takeover-able and self-heal on first acquire.
    FilterDefinition<LeaseDocument> Expired() {
        var serializer     = (IBsonDocumentSerializer)Leases.DocumentSerializer;
        var lastRenewedAt  = ElementName(serializer, nameof(LeaseDocument.LastRenewedAt));
        var durationMillis = ElementName(serializer, nameof(LeaseDocument.DurationMillis));

        return new BsonDocumentFilterDefinition<LeaseDocument>(
            new BsonDocument("$expr",
                new BsonDocument("$lte", new BsonArray {
                    new BsonDocument("$add", new BsonArray { $"${lastRenewedAt}", $"${durationMillis}" }),
                    "$$NOW"
                })
            )
        );
    }

    static string ElementName(IBsonDocumentSerializer serializer, string memberName) {
        if (!serializer.TryGetMemberSerializationInfo(memberName, out var info))
            throw new InvalidOperationException($"No BSON element mapping for {nameof(LeaseDocument)}.{memberName}");

        return info.ElementName;
    }

    static FilterDefinitionBuilder<LeaseDocument> Filter => Builders<LeaseDocument>.Filter;

    static UpdateDefinitionBuilder<LeaseDocument> Update => Builders<LeaseDocument>.Update;

    [BsonIgnoreExtraElements]
    public record LeaseDocument([property: BsonId] string Id, string Token, DateTime LastRenewedAt, long DurationMillis);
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
