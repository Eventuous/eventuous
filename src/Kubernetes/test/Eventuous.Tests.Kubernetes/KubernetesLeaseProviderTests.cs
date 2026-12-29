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

    KubernetesLeaseProvider NewProvider(TimeProvider? timeProvider = null)
        => timeProvider is null ? new(fixture.Client, Namespace) : new(fixture.Client, Namespace, timeProvider);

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
    public async Task Lease_names_are_lowercase_for_all_operations() {
        var provider     = NewProvider();
        var id           = $"Group-{Guid.NewGuid():N}";
        var normalizedId = id.ToLowerInvariant();

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Id).IsEqualTo(normalizedId);

        var doc = await ReadLease(normalizedId);
        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Metadata.Name).IsEqualTo(normalizedId);

        var uppercaseLease = lease with { Id = id };
        var renewed        = await provider.Renew(uppercaseLease, CancellationToken.None);
        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Id).IsEqualTo(normalizedId);

        await provider.Release(renewed with { Id = id }, CancellationToken.None);

        var reacquired = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(reacquired).IsNotNull();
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
        var time     = new FakeTimeProvider();
        var provider = NewProvider(time);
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

        // The first observation cannot use the standby's wall clock to declare the lease expired.
        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(lease).IsNull();

        time.Advance(TimeSpan.FromSeconds(16));
        lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Token).IsNotEqualTo("old-token");
    }

    [Test]
    public async Task Renewal_resets_the_standby_expiry_observation() {
        var holder  = NewProvider();
        var time    = new FakeTimeProvider();
        var standby = NewProvider(time);
        var id      = Guid.NewGuid().ToString("N");

        var held = await holder.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(held).IsNotNull();

        // Make the holder's timestamp look expired to a standby using its own wall clock.
        var doc = await ReadLease(id);
        doc!.Spec!.RenewTime = DateTime.UtcNow - TimeSpan.FromHours(1);
        await fixture.Client.CoordinationV1.ReplaceNamespacedLeaseAsync(doc, id, Namespace, cancellationToken: CancellationToken.None);

        var first = await standby.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(first).IsNull();

        time.Advance(TimeSpan.FromSeconds(16));
        var renewed = await holder.Renew(held!, CancellationToken.None);
        await Assert.That(renewed).IsNotNull();

        var contender = await standby.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(contender).IsNull();

        time.Advance(TimeSpan.FromSeconds(16));
        var takenOver = await standby.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(takenOver).IsNotNull();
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

    sealed class FakeTimeProvider : TimeProvider {
        long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => _timestamp;

        public void Advance(TimeSpan delay) => _timestamp += delay.Ticks;
    }
}
