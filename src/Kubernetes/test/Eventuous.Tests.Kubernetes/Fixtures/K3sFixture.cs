// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text;
using k8s;
using Testcontainers.K3s;
using TUnit.Core.Interfaces;

namespace Eventuous.Tests.Kubernetes.Fixtures;

public sealed class K3sFixture : IAsyncInitializer, IAsyncDisposable {
    public IKubernetes Client { get; private set; } = null!;

    K3sContainer _container = null!;

    public async Task InitializeAsync() {
        _container = new K3sBuilder().Build();
        await _container.StartAsync();

        var kubeconfig = await _container.GetKubeconfigAsync();
        await using var stream = new MemoryStream(Encoding.UTF8.GetBytes(kubeconfig));
        var config = KubernetesClientConfiguration.BuildConfigFromConfigFile(stream);
        Client = new k8s.Kubernetes(config);
    }

    public async ValueTask DisposeAsync() {
        Client?.Dispose();
        if (_container is not null) await _container.DisposeAsync();
    }
}
