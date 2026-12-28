// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Azure.Storage.Blobs.Models;
using Azure.Storage.Blobs.Specialized;
using Eventuous.Azure.Storage.Blobs;
using Eventuous.Tests.Azure.Storage.Blobs.Fixtures;

namespace Eventuous.Tests.Azure.Storage.Blobs;

[ClassDataSource<IntegrationFixture>]
public class BlobLeaseProviderTests(IntegrationFixture fixture) {
    async Task<(BlobLeaseProvider Store, string Container)> Setup(string scenario) {
        var containerName = $"leases-{scenario}";
        var container = fixture.BlobServiceClient.GetBlobContainerClient(containerName);
        await container.CreateAsync();

        return (new BlobLeaseProvider(container), containerName);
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
        await Assert.That(props.Value.LeaseStatus).IsEqualTo(LeaseStatus.Locked);
        await Assert.That(props.Value.LeaseState).IsEqualTo(LeaseState.Leased);
    }

    [Test]
    public async Task Acquire_records_period_in_blob_content() {
        var (store, container) = await Setup("acquire-content");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        var blob    = fixture.BlobServiceClient.GetBlobContainerClient(container).GetBlobClient("group");
        var content = await blob.DownloadContentAsync(CancellationToken.None);

        await Assert.That(content.Value.Content.ToString()).IsEqualTo(TimeSpan.FromSeconds(15).Ticks.ToString());
    }

    [Test]
    public async Task Acquire_returns_deadline_about_one_ttl_out() {
        var (store, _) = await Setup("deadline");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);

        // The server starts the lease clock when it processes the acquire, so the response's
        // server time plus the duration is the deadline the server enforces (one-second headers).
        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.ExpiresAt - DateTimeOffset.UtcNow).IsGreaterThan(TimeSpan.FromSeconds(13));
        await Assert.That(lease.ExpiresAt - DateTimeOffset.UtcNow).IsLessThan(TimeSpan.FromSeconds(17));
    }

    [Test]
    public async Task Acquire_while_held_returns_null() {
        var (store, _) = await Setup("acquire-held");

        var first = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        var second = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsNull();
    }

    [Test]
    public async Task Broken_lease_can_be_taken_over() {
        var (store, container) = await Setup("takeover");

        var first = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(first).IsNotNull();

        // Stand-in for expiry: a zero-period break leaves the lease immediately acquirable.
        var blob = fixture.BlobServiceClient.GetBlobContainerClient(container).GetBlobClient("group");
        await blob.GetBlobLeaseClient(first!.Token).BreakAsync(TimeSpan.Zero);

        var second = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(second).IsNotNull();
        await Assert.That(second!.Token).IsNotEqualTo(first.Token);
    }

    [Test]
    public async Task Concurrent_acquire_has_exactly_one_winner() {
        var (store1, container) = await Setup("race");
        var store2 = new BlobLeaseProvider(fixture.BlobServiceClient.GetBlobContainerClient(container));

        var results = await Task.WhenAll(
            store1.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None).AsTask(),
            store2.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None).AsTask()
        );

        await Assert.That(results.Count(r => r != null)).IsEqualTo(1);
    }

    [Test]
    public async Task Renew_extends_expiry_and_returns_renewed_lease() {
        var (store, _) = await Setup("renew");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        await Task.Delay(1100); // Cross a second boundary: the Date header has one-second precision.

        var renewed = await store.Renew(lease!, CancellationToken.None);

        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Token).IsEqualTo(lease!.Token);
        await Assert.That(renewed.ExpiresAt).IsGreaterThan(lease.ExpiresAt);
    }

    [Test]
    public async Task Renew_after_release_returns_null() {
        var (store, _) = await Setup("renew-after-release");

        var lease = await store.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await store.Release(lease!, CancellationToken.None);

        var renewed = await store.Renew(lease!, CancellationToken.None);

        await Assert.That(renewed).IsNull();
    }

    [Test]
    public async Task Renew_after_takeover_returns_null() {
        var (store1, container) = await Setup("renew-after-takeover");
        var store2 = new BlobLeaseProvider(fixture.BlobServiceClient.GetBlobContainerClient(container));

        var lease1 = await store1.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease1).IsNotNull();

        var blob = fixture.BlobServiceClient.GetBlobContainerClient(container).GetBlobClient("group");
        await blob.GetBlobLeaseClient(lease1!.Token).BreakAsync(TimeSpan.Zero);

        var lease2 = await store2.TryAcquire("group", TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease2).IsNotNull();

        var renewed = await store1.Renew(lease1, CancellationToken.None);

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
}
