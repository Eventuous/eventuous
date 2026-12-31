// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Projections.MongoDB;
using Eventuous.Tests.Projections.MongoDB.Fixtures;
using MongoDB.Bson;
using MongoDB.Driver;

namespace Eventuous.Tests.Projections.MongoDB;

[ClassDataSource<MongoLeaseFixture>]
public class MongoLeaseProviderTests(MongoLeaseFixture fixture) {
    MongoLeaseProvider NewStore() => new(fixture.Mongo);

    IMongoCollection<MongoLeaseProvider.LeaseDocument> Collection => fixture.Mongo.GetCollection<MongoLeaseProvider.LeaseDocument>("lease");
    IMongoCollection<BsonDocument> RawCollection => fixture.Mongo.GetCollection<BsonDocument>("lease");

    [Test]
    public async Task Acquire_on_empty_collection_creates_lease_document() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Id).IsEqualTo(id);
        await Assert.That(lease.Token).IsNotNullOrEmpty();

        var doc = await Collection.Find(x => x.Id == id).SingleAsync();
        await Assert.That(doc.Token).IsEqualTo(lease.Token);
        await Assert.That(doc.DurationMillis).IsEqualTo((long)TimeSpan.FromSeconds(15).TotalMilliseconds);
    }

    [Test]
    public async Task Acquire_while_held_returns_null() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var first  = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        var second = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsNull();
    }

    [Test]
    public async Task Acquire_while_held_with_registered_conventions_returns_null() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var first  = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        var second = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsNull();

        var doc = await RawCollection.Find(Builders<BsonDocument>.Filter.Eq("_id", id)).SingleAsync();

        await Assert.That(doc.Contains("token")).IsTrue();
        await Assert.That(doc.Contains("lastRenewedAt")).IsTrue();
        await Assert.That(doc.Contains("durationMillis")).IsTrue();
        await Assert.That(doc.Contains("Token")).IsFalse();
        await Assert.That(doc.Contains("LastRenewedAt")).IsFalse();
        await Assert.That(doc.Contains("DurationMillis")).IsFalse();
    }

    [Test]
    public async Task Expired_lease_can_be_taken_over() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        await Collection.InsertOneAsync(new MongoLeaseProvider.LeaseDocument(id, "old-token", DateTime.UtcNow - TimeSpan.FromHours(1), (long)TimeSpan.FromSeconds(15).TotalMilliseconds));

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Token).IsNotEqualTo("old-token");
    }

    [Test]
    public async Task Concurrent_takeover_of_expired_lease_has_exactly_one_winner() {
        var store1 = NewStore();
        var store2 = NewStore();
        var id     = Guid.NewGuid().ToString("N");

        await Collection.InsertOneAsync(new MongoLeaseProvider.LeaseDocument(id, "old-token", DateTime.UtcNow - TimeSpan.FromHours(1), (long)TimeSpan.FromSeconds(15).TotalMilliseconds));

        var results = await Task.WhenAll(
            store1.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None).AsTask(),
            store2.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None).AsTask()
        );

        await Assert.That(results.Count(r => r != null)).IsEqualTo(1);
    }

    [Test]
    public async Task Renew_advances_server_timestamp_and_returns_renewed_lease() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        var before = await Collection.Find(x => x.Id == id).SingleAsync();

        // $currentDate has millisecond precision; ensure the renew lands in a later millisecond.
        await Task.Delay(50);

        var renewed = await store.Renew(lease!, CancellationToken.None);

        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Token).IsEqualTo(lease!.Token);

        var doc = await Collection.Find(x => x.Id == id).SingleAsync();
        await Assert.That(doc.Token).IsEqualTo(lease.Token);
        await Assert.That(doc.LastRenewedAt).IsGreaterThan(before.LastRenewedAt);
    }

    [Test]
    public async Task Renew_with_wrong_token_returns_null() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        var bogus = lease! with { Token = "not-the-token" };
        var renewed = await store.Renew(bogus, CancellationToken.None);

        await Assert.That(renewed).IsNull();
    }

    [Test]
    public async Task Renew_after_release_returns_null() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.Release(lease!, CancellationToken.None);

        var renewed = await store.Renew(lease!, CancellationToken.None);

        await Assert.That(renewed).IsNull();
    }

    [Test]
    public async Task Release_allows_immediate_reacquire() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        await store.Release(lease!, CancellationToken.None);

        var reacquired = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(reacquired).IsNotNull();
    }
}
