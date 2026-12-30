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
    public async Task Case_sensitive_ids_keep_logical_identity_and_distinct_dns_safe_leases() {
        var provider = NewProvider();
        var upperId  = $"Group-{Guid.NewGuid():N}";
        var lowerId  = upperId.ToLowerInvariant();

        var upper = await provider.TryAcquire(upperId, TimeSpan.FromSeconds(15), CancellationToken.None);
        var lower = await provider.TryAcquire(lowerId, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(upper).IsNotNull();
        await Assert.That(lower).IsNotNull();
        await Assert.That(upper!.Id).IsEqualTo(upperId);
        await Assert.That(lower!.Id).IsEqualTo(lowerId);

        var docs = await fixture.Client.CoordinationV1.ListNamespacedLeaseAsync(Namespace, cancellationToken: CancellationToken.None);
        var upperDoc = docs.Items.Single(d => d.Spec?.HolderIdentity == upper.Token);
        var lowerDoc = docs.Items.Single(d => d.Spec?.HolderIdentity == lower.Token);

        await Assert.That(upperDoc.Metadata.Name).IsNotEqualTo(lowerDoc.Metadata.Name);
        await Assert.That(upperDoc.Metadata.Name).IsEqualTo(upperDoc.Metadata.Name.ToLowerInvariant());
        await Assert.That(lowerDoc.Metadata.Name).IsEqualTo(lowerDoc.Metadata.Name.ToLowerInvariant());

        var renewed = await provider.Renew(upper, CancellationToken.None);
        await Assert.That(renewed).IsNotNull();
        await Assert.That(renewed!.Id).IsEqualTo(upperId);

        await provider.Release(renewed, CancellationToken.None);

        var released = await ReadLease(upperDoc.Metadata.Name);
        await Assert.That(released).IsNotNull();
        await Assert.That(released!.Spec!.HolderIdentity).IsNull();

        var reacquired = await provider.TryAcquire(upperId, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(reacquired).IsNotNull();
        await Assert.That(reacquired!.Id).IsEqualTo(upperId);

        await provider.Release(lower, CancellationToken.None);
        await provider.Release(reacquired, CancellationToken.None);
    }

    [Test]
    public async Task Lowercase_dns_safe_ids_keep_their_existing_resource_name() {
        var provider = NewProvider();
        var id       = $"group-{Guid.NewGuid():N}";

        var lease = await provider.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);

        await Assert.That(lease).IsNotNull();
        await Assert.That(lease!.Id).IsEqualTo(id);

        var doc = await ReadLease(id);
        await Assert.That(doc).IsNotNull();
        await Assert.That(doc!.Spec!.HolderIdentity).IsEqualTo(lease.Token);

        await provider.Release(lease, CancellationToken.None);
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

        // Seed a held lease with an old RenewTime, bypassing the provider.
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
    public async Task Metadata_updates_do_not_count_as_lease_renewal() {
        var holder  = NewProvider();
        var time    = new FakeTimeProvider();
        var standby = NewProvider(time);
        var id      = Guid.NewGuid().ToString("N");

        var held = await holder.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(held).IsNotNull();

        var firstObservation = await standby.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(firstObservation).IsNull();

        time.Advance(TimeSpan.FromSeconds(10));
        await UpdateMetadata("first");

        var afterFirstUpdate = await standby.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(afterFirstUpdate).IsNull();

        time.Advance(TimeSpan.FromSeconds(10));
        await UpdateMetadata("second");

        // Twenty seconds have elapsed; metadata-only updates must not restart the expiry observation.
        var takenOver = await standby.TryAcquire(id, TimeSpan.FromSeconds(15), CancellationToken.None);
        await Assert.That(takenOver).IsNotNull();

        async Task UpdateMetadata(string value) {
            var doc = await ReadLease(id);
            var resourceVersion = doc!.Metadata.ResourceVersion;
            doc.Metadata.Annotations = new Dictionary<string, string> { ["eventuous.tests/update"] = value };

            var updated = await fixture.Client.CoordinationV1.ReplaceNamespacedLeaseAsync(doc, id, Namespace, cancellationToken: CancellationToken.None);
            await Assert.That(updated.Metadata.ResourceVersion).IsNotEqualTo(resourceVersion);
        }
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
