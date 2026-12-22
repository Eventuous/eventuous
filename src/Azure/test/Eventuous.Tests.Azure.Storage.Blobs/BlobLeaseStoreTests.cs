// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Azure.Storage.Blobs.Models;
using Eventuous.Azure.Storage.Blobs;
using Eventuous.Tests.Azure.Storage.Blobs.Fixtures;

namespace Eventuous.Tests.Azure.Storage.Blobs;

[ClassDataSource<IntegrationFixture>]
public class BlobLeaseStoreTests(IntegrationFixture fixture) {
    async Task<(BlobLeaseStore Store, string Container)> Setup(string scenario) {
        var containerName = $"leases-{scenario}";
        var container = fixture.BlobServiceClient.GetBlobContainerClient(containerName);
        await container.CreateAsync();

        return (new BlobLeaseStore(container), containerName);
    }

    [Test]
    public async Task Acquire_on_empty_container_creates_lease_blob() {
        var (store, container) = await Setup("acquire-empty");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Id).IsEqualTo("group");
        await Assert.That(lease.Token).IsNotNullOrEmpty();

        var blob = fixture.BlobServiceClient.GetBlobContainerClient(container).GetBlobClient("group");
        var props = await blob.GetPropertiesAsync();
        await Assert.That(props.Value.Metadata["token"]).IsEqualTo(lease.Token);
        await Assert.That(props.Value.Metadata.ContainsKey("expires")).IsTrue();
    }

    [Test]
    public async Task Acquire_while_held_returns_null() {
        var (store, _) = await Setup("acquire-held");

        var first = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        var second = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsNull();
    }

    // Seeds a lease blob whose expiry is in the past. (Real expiry waits don't work in tests:
    // the Azure Date header has one-second precision, so a sub-second TTL still looks valid.)
    async Task SeedExpiredLease(string container, string leaseId, string token) {
        var blob = fixture.BlobServiceClient.GetBlobContainerClient(container).GetBlobClient(leaseId);
        var past = DateTimeOffset.UtcNow - TimeSpan.FromHours(1);

        await blob.UploadAsync(
            BinaryData.FromString(token),
            new BlobUploadOptions {
                Metadata = new Dictionary<string, string> {
                    ["token"]   = token,
                    ["expires"] = past.ToString("O", System.Globalization.CultureInfo.InvariantCulture)
                }
            }
        );
    }

    [Test]
    public async Task Expired_lease_can_be_taken_over() {
        var (store, container) = await Setup("takeover");
        await SeedExpiredLease(container, "group", "old-token");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Token).IsNotEqualTo("old-token");
    }

    [Test]
    public async Task Concurrent_takeover_of_expired_lease_has_exactly_one_winner() {
        var (store1, container) = await Setup("race");
        var store2 = new BlobLeaseStore(fixture.BlobServiceClient.GetBlobContainerClient(container));
        await SeedExpiredLease(container, "group", "old-token");

        var results = await Task.WhenAll(
            store1.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None).AsTask(),
            store2.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None).AsTask()
        );

        await Assert.That(results.Count(r => r != null)).IsEqualTo(1);
    }

    [Test]
    public async Task Renew_extends_expiry_and_returns_renewed_lease() {
        var (store, container) = await Setup("renew");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        var renewed = await store.Renew(lease!, TimeSpan.FromSeconds(60), CancellationToken.None);

        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Token).IsEqualTo(lease!.Token);
        await Assert.That(renewed.ExpiresAt).IsGreaterThan(lease.ExpiresAt);

        var props = await fixture.BlobServiceClient.GetBlobContainerClient(container).GetBlobClient("group").GetPropertiesAsync();
        await Assert.That(props.Value.Metadata["token"]).IsEqualTo(lease.Token);
    }

    [Test]
    public async Task Renew_after_release_returns_null() {
        var (store, _) = await Setup("renew-after-release");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.Release(lease!, CancellationToken.None);

        var renewed = await store.Renew(lease!, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(renewed).IsNull();
    }

    [Test]
    public async Task Release_allows_immediate_reacquire() {
        var (store, _) = await Setup("release");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        await store.Release(lease!, CancellationToken.None);

        var reacquired = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(reacquired).IsNotNull();
    }

    [Test]
    public async Task Renew_by_non_holder_returns_null() {
        var (store1, container) = await Setup("non-holder");
        var store2 = new BlobLeaseStore(fixture.BlobServiceClient.GetBlobContainerClient(container));

        var lease1 = await store1.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease1).IsNotNull();

        // Fabricate a lease with a wrong token to simulate a non-holder renew.
        var bogus = new Eventuous.Subscriptions.Leasing.Lease("group", "not-the-token", DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15));

        var renewed = await store2.Renew(bogus, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(renewed).IsNull();
    }
}
