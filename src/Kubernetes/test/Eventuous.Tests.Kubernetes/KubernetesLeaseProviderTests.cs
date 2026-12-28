// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Kubernetes;
using Eventuous.Tests.Kubernetes.Fixtures;
using k8s;
using k8s.Models;

namespace Eventuous.Tests.Kubernetes;

[ClassDataSource<K3sFixture>]
public class KubernetesLeaseProviderTests(K3sFixture fixture) {
    const string Namespace = "default";

    KubernetesLeaseProvider NewProvider() => new(fixture.Client, Namespace);

    async Task<V1Lease?> ReadLease(string name)
        => await fixture.Client.CoordinationV1.ReadNamespacedLeaseAsync(name, Namespace, cancellationToken: CancellationToken.None);

    [Test]
    public async Task Acquire_on_empty_namespace_creates_lease() {
        var provider = NewProvider();
        var id       = Guid.NewGuid().ToString("N");

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Id).IsEqualTo(id);
        await Assert.That(lease.Token).IsNotNullOrEmpty();

        var doc = await ReadLease(id);
        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Spec!.HolderIdentity).IsEqualTo(lease.Token);
        await Assert.That(doc.Spec.LeaseDurationSeconds).IsEqualTo(15);
    }

    [Test]
    public async Task Acquire_while_held_returns_null() {
        var provider = NewProvider();
        var id       = Guid.NewGuid().ToString("N");

        var first  = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        var second = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(first).IsNotNull();
        await Assert.That(second).IsNull();
    }

    [Test]
    public async Task Expired_lease_can_be_taken_over() {
        var provider = NewProvider();
        var id       = Guid.NewGuid().ToString("N");

        // Seed an expired lease directly: renewTime an hour in the past.
        var expired = new V1Lease {
            Metadata = new V1ObjectMeta { Name = id, NamespaceProperty = Namespace },
            Spec = new V1LeaseSpec {
                HolderIdentity       = "old-token",
                LeaseDurationSeconds = 15,
                AcquireTime          = DateTime.UtcNow - TimeSpan.FromHours(2),
                RenewTime            = DateTime.UtcNow - TimeSpan.FromHours(1),
                LeaseTransitions     = 0
            }
        };
        await fixture.Client.CoordinationV1.CreateNamespacedLeaseAsync(expired, Namespace, cancellationToken: CancellationToken.None);

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Token).IsNotEqualTo("old-token");
    }

    [Test]
    public async Task Concurrent_acquire_has_exactly_one_winner() {
        var provider1 = NewProvider();
        var provider2 = NewProvider();
        var id        = Guid.NewGuid().ToString("N");

        var results = await Task.WhenAll(
            provider1.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None).AsTask(),
            provider2.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None).AsTask()
        );

        await Assert.That(results.Count(r => r != null)).IsEqualTo(1);
    }

    [Test]
    public async Task Renew_keeps_the_lease_held() {
        var provider = NewProvider();
        var id       = Guid.NewGuid().ToString("N");

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        var renewed = await provider.Renew(lease!, CancellationToken.None);

        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Token).IsEqualTo(lease!.Token);

        // The lease is still held: another acquire must fail.
        var contender = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(contender).IsNull();
    }

    [Test]
    public async Task Renew_with_wrong_token_returns_null() {
        var provider = NewProvider();
        var id       = Guid.NewGuid().ToString("N");

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        var bogus   = lease! with { Token = "not-the-token" };
        var renewed = await provider.Renew(bogus, CancellationToken.None);

        await Assert.That(renewed).IsNull();
    }

    [Test]
    public async Task Renew_after_release_returns_null() {
        var provider = NewProvider();
        var id       = Guid.NewGuid().ToString("N");

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await provider.Release(lease!, CancellationToken.None);

        var renewed = await provider.Renew(lease!, CancellationToken.None);

        await Assert.That(renewed).IsNull();
    }

    [Test]
    public async Task Release_allows_immediate_reacquire() {
        var provider = NewProvider();
        var id       = Guid.NewGuid().ToString("N");

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNotNull();

        await provider.Release(lease!, CancellationToken.None);

        var reacquired = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(reacquired).IsNotNull();
    }
}
