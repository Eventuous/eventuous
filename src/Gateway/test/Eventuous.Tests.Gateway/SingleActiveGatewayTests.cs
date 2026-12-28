// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Gateway;
using Eventuous.Producers;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.SingleActive;
using Eventuous.Subscriptions.Filters;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

// ReSharper disable ClassNeverInstantiated.Local

namespace Eventuous.Tests.Gateway;

public class SingleActiveGatewayTests {
    [Test]
    public async Task Embedded_gateway_gets_no_own_hosted_service_and_producer_stays_ungated() {
        var services = new ServiceCollection();

        services.AddSingleActiveSubscriptions("group", ap => ap.AddGateway<TestSub, TestOptions, TestProducer, TestProduceOptions>("gw", RouteAndTransform));
        services.AddSubscription<TestSub, TestOptions>("plain", _ => { });

        await using var sp = services.BuildServiceProvider();

        var hosted = sp.GetServices<IHostedService>().ToArray();

        await Assert.That(hosted.Count(h => h is SingleActiveHostedService)).IsEqualTo(1);
        await Assert.That(hosted.Count(h => h is SubscriptionHostedService)).IsEqualTo(1); // only the top-level "plain" one

        // Producer is registered as an ungated singleton (BaseProducer is not an IHostedService,
        // so AddHostedServiceIfSupported registers no hosted service for it).
        await Assert.That(sp.GetService<TestProducer>()).IsNotNull();

        // The gateway subscription is resolvable as a concrete singleton.
        await Assert.That(sp.GetServices<TestSub>().Count()).IsEqualTo(2);
    }

    [Test]
    public async Task Embedded_gateway_subscribes_when_group_lease_is_held() {
        var services = new ServiceCollection();
        var health = new FakeHealth();

        services.AddSingleton<ISubscriptionHealth>(health);
        services.AddLeaseProvider(_ => new AlwaysAcquireLeaseProvider());

        services.AddSingleActiveSubscriptions("group", ap => ap.AddGateway<TestSub, TestOptions, TestProducer, TestProduceOptions>("gw", RouteAndTransform));

        await using var sp = services.BuildServiceProvider();
        var service = sp.GetServices<IHostedService>().OfType<SingleActiveHostedService>().Single();

        await service.StartAsync(CancellationToken.None);

        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(5);
        while (health.Healthy.Count == 0 && DateTime.UtcNow < deadline) await Task.Delay(10);

        await Assert.That(health.Healthy).Contains("gw");

        await service.StopAsync(CancellationToken.None);
    }

    static ValueTask<GatewayMessage<TestProduceOptions>[]> RouteAndTransform(object message) => new([]);

    // Test-only always-acquire store; production code never falls back to one — a group with no
    // lease provider configured fails at startup instead.
    class AlwaysAcquireLeaseProvider : ILeaseProvider {
        TimeSpan _ttl;

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
            _ttl = ttl;

            return new(new Lease(leaseId, Guid.NewGuid().ToString("N"), DateTimeOffset.UtcNow + ttl));
        }

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken)
            => new(lease with { ExpiresAt = DateTimeOffset.UtcNow + _ttl });

        public ValueTask Release(Lease lease, CancellationToken cancellationToken) => default;
    }

    class FakeHealth : ISubscriptionHealth {
        public List<string> Healthy   { get; } = [];
        public List<string> Unhealthy { get; } = [];
        public List<string> Removed   { get; } = [];

        public void ReportHealthy(string subscriptionId) => Healthy.Add(subscriptionId);

        public void ReportUnhealthy(string subscriptionId, Exception? exception) => Unhealthy.Add(subscriptionId);

        public void Remove(string subscriptionId) => Removed.Add(subscriptionId);
    }

    record TestOptions : SubscriptionOptions;

    class TestSub(TestOptions options, ConsumePipe consumePipe) : EventSubscription<TestOptions>(options, consumePipe, NullLoggerFactory.Instance, null) {
        protected override ValueTask Connect(SubscriptionRun run) => default;
    }

    class TestProducer : BaseProducer<TestProduceOptions> {
        protected override Task ProduceMessages(
                StreamName                   stream,
                IEnumerable<ProducedMessage> messages,
                TestProduceOptions?          options,
                CancellationToken            cancellationToken = default
            ) => Task.CompletedTask;
    }

    record TestProduceOptions;
}
