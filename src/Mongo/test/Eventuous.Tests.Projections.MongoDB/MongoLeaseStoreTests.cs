// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Projections.MongoDB;
using Eventuous.Subscriptions.Leasing;
using Eventuous.Tests.Projections.MongoDB.Fixtures;
using MongoDB.Driver;

namespace Eventuous.Tests.Projections.MongoDB;

[ClassDataSource<MongoLeaseFixture>]
public class MongoLeaseStoreTests(MongoLeaseFixture fixture) {
    MongoLeaseStore NewStore() => new(fixture.Mongo);

    IMongoCollection<MongoLeaseStore.LeaseDocument> Collection => fixture.Mongo.GetCollection<MongoLeaseStore.LeaseDocument>("lease");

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
        await Assert.That(doc.DurationTicks).IsEqualTo(TimeSpan.FromSeconds(15).Ticks);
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
    public async Task Expired_lease_can_be_taken_over() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        await Collection.InsertOneAsync(new MongoLeaseStore.LeaseDocument(id, "old-token", DateTime.UtcNow - TimeSpan.FromHours(1), TimeSpan.FromSeconds(15).Ticks));

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Token).IsNotEqualTo("old-token");
    }

    [Test]
    public async Task Concurrent_takeover_of_expired_lease_has_exactly_one_winner() {
        var store1 = NewStore();
        var store2 = NewStore();
        var id     = Guid.NewGuid().ToString("N");

        await Collection.InsertOneAsync(new MongoLeaseStore.LeaseDocument(id, "old-token", DateTime.UtcNow - TimeSpan.FromHours(1), TimeSpan.FromSeconds(15).Ticks));

        var results = await Task.WhenAll(
            store1.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None).AsTask(),
            store2.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None).AsTask()
        );

        await Assert.That(results.Count(r => r != null)).IsEqualTo(1);
    }

    [Test]
    public async Task Renew_extends_expiry_and_returns_renewed_lease() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        var lease = await store.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        var renewed = await store.Renew(lease!, CancellationToken.None);

        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Token).IsEqualTo(lease!.Token);
        await Assert.That(renewed.ExpiresAt).IsGreaterThan(lease.ExpiresAt);

        var doc = await Collection.Find(x => x.Id == id).SingleAsync();
        await Assert.That(doc.Token).IsEqualTo(lease.Token);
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
    public async Task Renew_without_recorded_period_throws() {
        var store = NewStore();
        var id    = Guid.NewGuid().ToString("N");

        // A document written before the period was recorded must not renew silently for zero.
        await Collection.InsertOneAsync(new MongoLeaseStore.LeaseDocument(id, "token", DateTime.UtcNow + TimeSpan.FromMinutes(1), 0));

        var lease = new Lease(id, "token", DateTimeOffset.UtcNow + TimeSpan.FromMinutes(1));

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.Renew(lease, CancellationToken.None).AsTask());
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
