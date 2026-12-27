// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.Leasing;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class ActivePassiveHostedServiceTests {
    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(50);

    static ServiceProvider BuildProvider(ILeaseStore leaseStore, Action<ActivePassiveOptions>? configure = null) {
        var services = new ServiceCollection();
        services.AddSingleton(leaseStore);
        services.Configure<ActivePassiveOptions>(o => {
            o.LeaseDuration = TimeSpan.FromSeconds(15);
            o.RenewInterval   = Fast;
            o.RetryInterval  = Fast;
            configure?.Invoke(o);
        });

        return services.BuildServiceProvider();
    }

    static ActivePassiveHostedService CreateService(ActivePassiveGroup group, IServiceProvider sp, FakeHealth? health = null)
        => new(group, sp, health, null);

    static async Task WaitFor(Func<bool> condition, string because, int timeoutMs = 5000) {
        var deadline = DateTime.UtcNow + TimeSpan.FromMilliseconds(timeoutMs);

        while (DateTime.UtcNow < deadline) {
            if (condition()) return;

            await Task.Delay(10);
        }

        condition().ShouldBeTrue(because);
    }

    [Test]
    public async Task Acquire_then_subscribe_and_shutdown_releases_lease() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseStore();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.SubscribeCalls == 1, "subscription should be started once the lease is acquired");
        health.Healthy.ShouldContain("sub1");

        await service.StopAsync(CancellationToken.None);

        sub.UnsubscribeCalls.ShouldBe(1);
        store.ReleaseCalls.ShouldBe(1);
    }

    [Test]
    public async Task Group_is_active_while_subscriptions_run_and_inactive_after_shutdown() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseStore();

        group.AddResolver(_ => sub);
        group.IsActive.ShouldBeFalse();

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => group.IsActive, "the group is active once the lease is acquired and subscriptions are started");
        sub.SubscribeCalls.ShouldBe(1);

        await service.StopAsync(CancellationToken.None);

        group.IsActive.ShouldBeFalse();
    }

    [Test]
    public async Task Group_is_inactive_again_after_lease_loss() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseStore();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => group.IsActive, "the group is active once the lease is acquired");

        store.RenewSucceeds   = false;
        store.AcquireSucceeds = false;

        await WaitFor(() => !group.IsActive, "the group is inactive once the failed renew tears it down");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Subscribe_failure_reports_unhealthy() {
        var group  = new ActivePassiveGroup("test");
        var sub    = new FakeSubscription("sub1") { FailNextSubscribes = 1 };
        var store  = new FakeLeaseStore();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => health.Unhealthy.Contains("sub1"), "a Subscribe that throws is reported unhealthy even though OnDropped never fires");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Persistent_subscribe_failure_keeps_the_health_report_between_attempts() {
        var group  = new ActivePassiveGroup("test");
        var sub    = new FakeSubscription("sub1") { AlwaysFail = true };
        var store  = new FakeLeaseStore();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        // Several acquire attempts cycle through failure and teardown; the report must survive them all.
        await WaitFor(() => store.AcquireCalls >= 3, "the group retries acquisition after each failure");
        await WaitFor(() => health.Unhealthy.Contains("sub1"), "a Subscribe that throws is reported unhealthy");

        health.Removed.ShouldNotContain("sub1");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Recovery_after_failure_overwrites_the_kept_health_report() {
        var group  = new ActivePassiveGroup("test");
        var sub    = new FakeSubscription("sub1") { FailNextSubscribes = 2 };
        var store  = new FakeLeaseStore();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => health.Healthy.Contains("sub1"), "a later successful attempt reports healthy again");

        health.Removed.ShouldNotContain("sub1");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Shutdown_removes_health_reports() {
        var group  = new ActivePassiveGroup("test");
        var sub    = new FakeSubscription("sub1");
        var store  = new FakeLeaseStore();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => health.Healthy.Contains("sub1"), "subscribed reports healthy");

        await service.StopAsync(CancellationToken.None);

        health.Removed.ShouldContain("sub1");
    }

    [Test]
    public async Task Lease_loss_removes_health_reports_so_a_demoted_instance_does_not_stay_red() {
        var group  = new ActivePassiveGroup("test");
        var sub    = new FakeSubscription("sub1");
        var store  = new FakeLeaseStore();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => health.Healthy.Contains("sub1"), "subscribed reports healthy");

        store.RenewSucceeds   = false;
        store.AcquireSucceeds = false;

        await WaitFor(() => health.Removed.Contains("sub1"), "teardown after lease loss removes the report");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Hold_without_connecting_until_lease_is_free() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseStore { AcquireSucceeds = false };

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await Task.Delay(300);

        sub.SubscribeCalls.ShouldBe(0, "a holding instance must not subscribe");
        store.AcquireCalls.ShouldBeGreaterThan(1, "a holding instance keeps retrying");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Renew_failure_stops_the_group_and_returns_to_holding() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseStore { RenewSucceeds = false };

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.SubscribeCalls == 1, "subscription starts after acquire");
        await WaitFor(() => sub.UnsubscribeCalls == 1, "a failed renew stops the group's subscriptions");

        store.ReleaseCalls.ShouldBeGreaterThanOrEqualTo(1);

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Lease_is_renewed_while_a_subscription_is_still_connecting() {
        var group = new ActivePassiveGroup("test");
        var sub   = new GatedSubscription("sub1");
        var store = new FakeLeaseStore();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => store.RenewCalls >= 1, "the lease must be renewed while the subscription is still connecting");
        sub.SubscribeCalls.ShouldBe(1);
        sub.Completed.ShouldBeFalse("the subscription is still connecting, yet the lease is already being renewed");

        sub.Gate.SetResult();

        await WaitFor(() => sub.Completed, "the subscription completes once its connect finishes");

        await service.StopAsync(CancellationToken.None);

        sub.UnsubscribeCalls.ShouldBe(1);
        store.ReleaseCalls.ShouldBe(1);
    }

    [Test]
    public async Task Lease_lost_while_a_subscription_is_still_connecting_cancels_the_connect_and_tears_down() {
        var group = new ActivePassiveGroup("test");
        var sub   = new GatedSubscription("sub1");
        var store = new FakeLeaseStore { RenewSucceeds = false };

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.SawCancellation, "a lease lost mid-startup must cancel the in-progress connect, not leave it running past the lease");
        await WaitFor(() => sub.UnsubscribeCalls >= 1, "the started subscriptions are torn down after lease loss");

        store.ReleaseCalls.ShouldBeGreaterThanOrEqualTo(1);

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    [Timeout(10_000)]
    public async Task Lease_loss_bounds_unsubscribe_by_the_lease_deadline() {
        var group = new ActivePassiveGroup("test");
        var sub   = new UnsubscribeProbeSubscription("sub1") { BlockOnUnsubscribe = true };
        var store = new FakeLeaseStore { RenewSucceeds = false };

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.SawCancellation, "a lost lease must bound the unsubscribe wait instead of waiting unboundedly");
        await WaitFor(() => store.ReleaseCalls >= 1, "the lease is released after the bounded teardown");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Shutdown_passes_a_bounded_token_to_unsubscribe() {
        var group = new ActivePassiveGroup("test");
        var sub   = new UnsubscribeProbeSubscription("sub1");
        var store = new FakeLeaseStore();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        await service.StopAsync(CancellationToken.None);

        sub.UnsubscribeCalls.ShouldBe(1);
        sub.TokenCanBeCanceled.ShouldBeTrue("teardown must be bounded by the lease deadline, not run with CancellationToken.None");
        store.ReleaseCalls.ShouldBe(1);
    }

    [Test]
    public async Task Terminal_subscription_failure_stops_the_group_releases_the_lease_and_retries() {
        var group = new ActivePassiveGroup("test");
        var sub   = new TerminalSubscription("sub1");
        var store = new FakeLeaseStore();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        sub.Terminate();

        await WaitFor(() => sub.UnsubscribeCalls >= 1, "a terminal failure stops the group's subscriptions");
        await WaitFor(() => store.ReleaseCalls >= 1, "the lease is released after teardown");
        await WaitFor(() => sub.SubscribeCalls >= 2, "the group retries acquisition and subscribes again");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Invalid_retry_interval_is_clamped_and_the_loop_keeps_polling() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseStore { AcquireSucceeds = false };

        group.AddResolver(_ => sub);

        // 100 days is beyond what Task.Delay accepts, so the raw value would fault the loop.
        using var sp = BuildProvider(store, o => o.RetryInterval = TimeSpan.FromDays(100));
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => store.AcquireCalls >= 2, "an invalid retry interval must be clamped, not fault the background loop");
        sub.SubscribeCalls.ShouldBe(0, "a holding instance must not subscribe");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Released_lease_is_taken_over_by_another_instance() {
        var groupA = new ActivePassiveGroup("test");
        var groupB = new ActivePassiveGroup("test");
        var subA   = new FakeSubscription("subA");
        var subB   = new FakeSubscription("subB");
        var store  = new SharedFakeLeaseStore();

        groupA.AddResolver(_ => subA);
        groupB.AddResolver(_ => subB);

        using var sp = BuildProvider(store);
        var serviceA = CreateService(groupA, sp);
        var serviceB = CreateService(groupB, sp);

        await serviceA.StartAsync(CancellationToken.None);
        await WaitFor(() => subA.SubscribeCalls == 1, "first instance acquires and subscribes");

        await serviceB.StartAsync(CancellationToken.None);
        await Task.Delay(200);
        subB.SubscribeCalls.ShouldBe(0, "second instance holds while the lease is taken");

        // A stops gracefully and releases the lease; B takes over on its next poll.
        await serviceA.StopAsync(CancellationToken.None);

        await WaitFor(() => subB.SubscribeCalls == 1, "after release, the holding instance takes over and subscribes");

        await serviceB.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Initial_connect_failure_tears_down_and_retries() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1") { FailNextSubscribes = 1 };
        var store = new FakeLeaseStore();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.SubscribeCalls >= 2, "after an initial connect failure the group retries acquisition and subscribes again");
        await WaitFor(() => sub.UnsubscribeCalls >= 1, "the failed attempt is torn down");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Start_without_lease_store_fails_loudly() {
        var group = new ActivePassiveGroup("test");
        group.AddResolver(_ => new FakeSubscription("sub1"));

        // No ILeaseStore registered anywhere — not global, not keyed.
        var services = new ServiceCollection();
        services.Configure<ActivePassiveOptions>(o => { o.RenewInterval = Fast; o.RetryInterval = Fast; });
        await using var sp = services.BuildServiceProvider();

        var service = CreateService(group, sp);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
        exception.Message.ShouldContain("no lease store configured");
        exception.Message.ShouldContain("AddLeaseStore");
    }

    class FakeSubscription(string id) : IMessageSubscription {
        public string SubscriptionId { get; } = id;
        public int SubscribeCalls;
        public int UnsubscribeCalls;
        public int FailNextSubscribes;
        public bool AlwaysFail;

        public ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken) {
            SubscribeCalls++;

            var shouldFail = AlwaysFail || FailNextSubscribes > 0;

            if (FailNextSubscribes > 0) FailNextSubscribes--;

            if (shouldFail) throw new InvalidOperationException("initial connect failed");

            onSubscribed(SubscriptionId);

            return default;
        }

        public ValueTask Unsubscribe(OnUnsubscribed onUnsubscribed, CancellationToken cancellationToken) {
            UnsubscribeCalls++;
            onUnsubscribed(SubscriptionId);

            return default;
        }
    }

    // Blocks in Subscribe until the gate opens or the given token is cancelled, so a test can hold
    // startup open and observe whether the token it was given gets cancelled.
    class GatedSubscription(string id) : IMessageSubscription {
        public string SubscriptionId { get; } = id;
        public TaskCompletionSource Gate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int  SubscribeCalls;
        public int  UnsubscribeCalls;
        public bool Completed;
        public bool SawCancellation;

        public async ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken) {
            SubscribeCalls++;

            try {
                await Gate.Task.WaitAsync(cancellationToken);
            } catch (OperationCanceledException) {
                SawCancellation = true;
                throw;
            }

            Completed = true;
            onSubscribed(SubscriptionId);
        }

        public ValueTask Unsubscribe(OnUnsubscribed onUnsubscribed, CancellationToken cancellationToken) {
            UnsubscribeCalls++;
            onUnsubscribed(SubscriptionId);

            return default;
        }
    }

    // Records the token Unsubscribe was given and can block on it, so a test can tell whether teardown
    // was bounded (token cancellable, then cancelled) or unbounded (CancellationToken.None).
    class UnsubscribeProbeSubscription(string id) : IMessageSubscription {
        public string SubscriptionId { get; } = id;
        public bool BlockOnUnsubscribe;
        public int  SubscribeCalls;
        public int  UnsubscribeCalls;
        public bool TokenCanBeCanceled;
        public bool SawCancellation;

        public ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken) {
            SubscribeCalls++;
            onSubscribed(SubscriptionId);

            return default;
        }

        public async ValueTask Unsubscribe(OnUnsubscribed onUnsubscribed, CancellationToken cancellationToken) {
            UnsubscribeCalls++;
            TokenCanBeCanceled = cancellationToken.CanBeCanceled;

            if (BlockOnUnsubscribe) {
                try {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                } catch (OperationCanceledException) {
                    SawCancellation = true;
                    throw;
                }
            }

            onUnsubscribed(SubscriptionId);
        }
    }

    [Test]
    public async Task Lease_duration_below_minimum_is_clamped() {
        var group = new ActivePassiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseStore();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store, o => o.LeaseDuration = TimeSpan.FromSeconds(1));
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription starts after acquire");

        store.LastAcquireTtl.ShouldBe(ActivePassiveOptions.MinLeaseDuration);

        await service.StopAsync(CancellationToken.None);
    }

    // Reports a terminal drop on demand, simulating a terminal supervisor failure (not a recoverable drop).
    class TerminalSubscription(string id) : IMessageSubscription {
        public string SubscriptionId { get; } = id;
        public int SubscribeCalls;
        public int UnsubscribeCalls;

        OnDropped? _onDropped;

        public void Terminate() => _onDropped?.Invoke(SubscriptionId, DropReason.Terminal, new InvalidOperationException("terminal failure"));

        public ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken) {
            SubscribeCalls++;
            _onDropped = onDropped;
            onSubscribed(SubscriptionId);

            return default;
        }

        public ValueTask Unsubscribe(OnUnsubscribed onUnsubscribed, CancellationToken cancellationToken) {
            UnsubscribeCalls++;
            onUnsubscribed(SubscriptionId);

            return default;
        }
    }

    class FakeLeaseStore : ILeaseStore {
        public bool      AcquireSucceeds = true;
        public bool      RenewSucceeds   = true;
        public int       AcquireCalls;
        public int       RenewCalls;
        public int       ReleaseCalls;
        public TimeSpan  LastAcquireTtl;

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
            AcquireCalls++;
            LastAcquireTtl = ttl;

            return new(AcquireSucceeds ? new Lease(leaseId, $"token-{AcquireCalls}", DateTimeOffset.UtcNow + ttl) : null);
        }

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
            RenewCalls++;

            return new(RenewSucceeds ? lease with { ExpiresAt = DateTimeOffset.UtcNow + LastAcquireTtl } : null);
        }

        public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
            ReleaseCalls++;

            return default;
        }
    }

    // Hands the lease to exactly one holder at a time; release frees it.
    class SharedFakeLeaseStore : ILeaseStore {
        string?  _holder;
        TimeSpan _ttl;

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
            if (_holder != null) return new((Lease?)null);

            _holder = $"token-{Guid.NewGuid():N}";
            _ttl    = ttl;

            return new(new Lease(leaseId, _holder, DateTimeOffset.UtcNow + ttl));
        }

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken)
            => new(_holder == lease.Token ? lease with { ExpiresAt = DateTimeOffset.UtcNow + _ttl } : null);

        public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
            if (_holder == lease.Token) _holder = null;

            return default;
        }
    }

    class FakeHealth : ISubscriptionHealth {
        public List<string> Healthy   { get; } = [];
        public List<string> Unhealthy { get; } = [];
        public List<string> Removed   { get; } = [];

        public void ReportHealthy(string subscriptionId)   => Healthy.Add(subscriptionId);
        public void ReportUnhealthy(string subscriptionId, Exception? exception) => Unhealthy.Add(subscriptionId);
        public void Remove(string subscriptionId) => Removed.Add(subscriptionId);
    }
}
