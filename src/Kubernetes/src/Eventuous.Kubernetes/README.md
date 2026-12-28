# Eventuous Kubernetes

Kubernetes lease provider for Eventuous single-active subscriptions, using `coordination.k8s.io/v1` Lease objects.

```csharp
services.AddLeaseProvider(sp => new KubernetesLeaseProvider(
    new CoordinationV1Api(KubernetesClientConfiguration.BuildDefaultConfig()),
    namespaceParameter: "my-namespace"
));
```

Requires RBAC permissions for `get`, `create`, `update` on `leases` in the target namespace.
