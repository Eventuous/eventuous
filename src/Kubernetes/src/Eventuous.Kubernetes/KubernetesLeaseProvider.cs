// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Net;
using Eventuous.Subscriptions.SingleActive;
using k8s.Autorest;

namespace Eventuous.Kubernetes;

/// <summary>
/// An <see cref="ILeaseProvider"/> over Kubernetes <c>coordination.k8s.io/v1</c> Lease objects.
/// One Lease per lease id, the holder identity as the token. Mutual exclusion uses the API server's
/// <c>resourceVersion</c> compare-and-swap: read, modify, replace — a stale resourceVersion is
/// rejected with 409 Conflict. Expiry uses local elapsed time since an unchanged lease record was
/// observed, rather than comparing the holder's timestamp with the standby's clock. The provider is
/// a singleton; it holds the API client, namespace, and expiry observations.
/// </summary>
public class KubernetesLeaseProvider : ILeaseProvider {
    readonly IKubernetes _client;
    readonly string      _namespace;
    readonly TimeProvider _timeProvider;
    readonly ConcurrentDictionary<string, LeaseObservation> _observations = new();

    public KubernetesLeaseProvider(IKubernetes client, string namespaceParameter = "default")
        : this(client, namespaceParameter, TimeProvider.System) { }

    internal KubernetesLeaseProvider(IKubernetes client, string namespaceParameter, TimeProvider timeProvider) {
        _client       = Ensure.NotNull(client);
        _namespace    = Ensure.NotEmptyString(namespaceParameter);
        _timeProvider = Ensure.NotNull(timeProvider);
    }

    public KubernetesLeaseProvider(KubernetesClientConfiguration config, string namespaceParameter = "default")
        : this(new k8s.Kubernetes(Ensure.NotNull(config)), namespaceParameter) { }

    public async ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
        var leaseName = DnsNameNormalizer.Normalize(leaseId);

        var token           = Guid.NewGuid().ToString("N");
        var durationSeconds = (int)Math.Ceiling(ttl.TotalSeconds);

        try {
            var existing = await _client.CoordinationV1.ReadNamespacedLeaseAsync(leaseName, _namespace, cancellationToken: cancellationToken).NoContext();

            if (existing.Spec?.HolderIdentity is { } holder && !IsExpired(leaseName, existing))
                return null;

            var transitions = existing.Spec?.LeaseTransitions ?? 0;
            existing.Spec = new V1LeaseSpec {
                HolderIdentity       = token,
                LeaseDurationSeconds = durationSeconds,
                AcquireTime          = DateTime.UtcNow,
                RenewTime            = DateTime.UtcNow,
                LeaseTransitions     = transitions + 1
            };

            await _client.CoordinationV1.ReplaceNamespacedLeaseAsync(existing, leaseName, _namespace, cancellationToken: cancellationToken).NoContext();

            _observations.TryRemove(leaseName, out _);

            return new Lease(leaseId, token);
        } catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.NotFound) {
            _observations.TryRemove(leaseName, out _);

            // No lease yet: create one. A conflict means someone else created it first.
            var created = new V1Lease {
                Metadata = new V1ObjectMeta { Name = leaseName, NamespaceProperty = _namespace },
                Spec = new V1LeaseSpec {
                    HolderIdentity       = token,
                    LeaseDurationSeconds = durationSeconds,
                    AcquireTime          = DateTime.UtcNow,
                    RenewTime            = DateTime.UtcNow,
                    LeaseTransitions     = 0
                }
            };

            try {
                await _client.CoordinationV1.CreateNamespacedLeaseAsync(created, _namespace, cancellationToken: cancellationToken).NoContext();

                _observations.TryRemove(leaseName, out _);

                return new Lease(leaseId, token);
            } catch (HttpOperationException createEx) when (createEx.Response.StatusCode == HttpStatusCode.Conflict) {
                return null;
            }
        } catch (HttpOperationException e) when (e.Response.StatusCode == HttpStatusCode.Conflict) {
            // resourceVersion CAS lost the race.
            return null;
        }
    }

    public async ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
        var leaseName = DnsNameNormalizer.Normalize(lease.Id);

        try {
            var existing = await _client.CoordinationV1.ReadNamespacedLeaseAsync(leaseName, _namespace, cancellationToken: cancellationToken).NoContext();

            if (existing.Spec?.HolderIdentity != lease.Token) return null;

            existing.Spec.RenewTime = DateTime.UtcNow;

            await _client.CoordinationV1.ReplaceNamespacedLeaseAsync(existing, leaseName, _namespace, cancellationToken: cancellationToken).NoContext();

            _observations.TryRemove(leaseName, out _);

            return lease;
        } catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict) {
            return null;
        }
    }

    public async ValueTask Release(Lease lease, CancellationToken cancellationToken) {
        var leaseName = DnsNameNormalizer.Normalize(lease.Id);

        try {
            var existing = await _client.CoordinationV1.ReadNamespacedLeaseAsync(leaseName, _namespace, cancellationToken: cancellationToken).NoContext();

            if (existing.Spec?.HolderIdentity != lease.Token) return;

            // Clear the holder so another instance can acquire immediately.
            existing.Spec.HolderIdentity = null;
            existing.Spec.RenewTime      = null;

            await _client.CoordinationV1.ReplaceNamespacedLeaseAsync(existing, leaseName, _namespace, cancellationToken: cancellationToken).NoContext();

            _observations.TryRemove(leaseName, out _);
        } catch (HttpOperationException e) when (e.Response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict) {
            _observations.TryRemove(leaseName, out _);

            // Already gone or someone else took over — releasing is best-effort.
        }
    }

    bool IsExpired(string leaseName, V1Lease lease) {
        if (lease.Spec is not { HolderIdentity: { } holder, RenewTime: { } renewTime, LeaseDurationSeconds: { } durationSeconds })
            return false;

        var observation = new LeaseObservation(holder, renewTime, durationSeconds, _timeProvider.GetTimestamp());
        var current = _observations.AddOrUpdate(
            leaseName,
            observation,
            // Metadata-only ResourceVersion changes are not renewals. The V1Lease resource version
            // still protects the replacement CAS.
            (_, existing) => existing.HolderIdentity == observation.HolderIdentity &&
                             existing.RenewTime == observation.RenewTime &&
                             existing.LeaseDurationSeconds == observation.LeaseDurationSeconds
                ? existing
                : observation
        );

        // A new observation is never expired: the holder's clock may be arbitrarily far from ours.
        return !ReferenceEquals(current, observation) &&
               _timeProvider.GetElapsedTime(current.FirstObservedAt) >= TimeSpan.FromSeconds(durationSeconds);
    }

    sealed record LeaseObservation(string HolderIdentity, DateTime RenewTime, int LeaseDurationSeconds, long FirstObservedAt);
}
