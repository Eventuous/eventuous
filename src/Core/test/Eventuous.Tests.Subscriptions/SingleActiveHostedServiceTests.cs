// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.SingleActive;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class SingleActiveHostedServiceTests {
    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(50);

    static ServiceProvider BuildProvider(ILeaseProvider leaseProvider)
        => BuildProvider(services => services.AddSingleton(leaseProvider));

    static ServiceProvider BuildProvider(Action<IServiceCollection> configureServices, TimeSpan? stopTimeout = null) {
        var services = new ServiceCollection();
        services.Configure<SingleActiveOptions>(o => {
            o.LeaseDuration = TimeSpan.FromSeconds(15);
            o.RenewInterval = Fast;
            o.RetryInterval = Fast;

            if (stopTimeout is { } timeout) o.StopTimeout = timeout;
        });
        configureServices(services);

        return services.BuildServiceProvider();
    }

    static SingleActiveHostedService CreateService(SingleActiveGroup group, IServiceProvider sp, FakeHealth? health = null)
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
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1");
        var store  = new FakeLeaseProvider();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.Subscribed.Task.IsCompleted, "subscription should be started once the lease is acquired");
        health.Healthy.ShouldContain("sub1");

        await service.StopAsync(CancellationToken.None);

        sub.UnsubscribeCalls.ShouldBe(1);
        store.ReleaseCalls.ShouldBe(1);
    }

    [Test]
    public async Task Group_is_active_while_subscriptions_run_and_inactive_after_shutdown() {
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseProvider();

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
    public async Task Subscribe_failure_reports_unhealthy_tears_down_and_retries() {
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1") { FailNextSubscribes = 1 };
        var store  = new FakeLeaseProvider();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => health.Unhealthy.Contains("sub1"), "a Subscribe that throws is reported unhealthy even though OnDropped never fires");
        await WaitFor(() => sub.UnsubscribeCalls >= 1, "the failed attempt is torn down");
        await WaitFor(() => sub.SubscribeCalls >= 2, "after an initial connect failure the group retries acquisition and subscribes again");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Persistent_subscribe_failure_keeps_the_health_report_between_attempts() {
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1") { AlwaysFail = true };
        var store  = new FakeLeaseProvider();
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
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1") { FailNextSubscribes = 2 };
        var store  = new FakeLeaseProvider();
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
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1");
        var store  = new FakeLeaseProvider();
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
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1");
        var store  = new FakeLeaseProvider();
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
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseProvider { AcquireSucceeds = false };

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => store.AcquireCalls >= 2, "a holding instance keeps retrying");

        sub.SubscribeCalls.ShouldBe(0, "a holding instance must not subscribe");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Renew_failure_stops_the_group_and_returns_to_holding() {
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => group.IsActive, "the group is active once the lease is acquired");

        store.RenewSucceeds   = false;
        store.AcquireSucceeds = false;

        await WaitFor(() => sub.UnsubscribeCalls == 1, "a failed renew stops the group's subscriptions");

        group.IsActive.ShouldBeFalse("the group is inactive again after the failed renew tears it down");
        store.ReleaseCalls.ShouldBeGreaterThanOrEqualTo(1);

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Lease_is_renewed_while_a_subscription_is_still_connecting() {
        var group = new SingleActiveGroup("test");
        var sub   = new GatedSubscription("sub1");
        var store = new FakeLeaseProvider();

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
        var group = new SingleActiveGroup("test");
        var sub   = new GatedSubscription("sub1");
        var store = new FakeLeaseProvider { RenewSucceeds = false };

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
        var group = new SingleActiveGroup("test");
        var sub   = new UnsubscribeProbeSubscription("sub1") { BlockOnUnsubscribe = true };
        var store = new FakeLeaseProvider { RenewSucceeds = false };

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
        var group = new SingleActiveGroup("test");
        var sub   = new UnsubscribeProbeSubscription("sub1");
        var store = new FakeLeaseProvider();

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
    public async Task Graceful_shutdown_renews_the_lease_while_the_drain_is_in_progress() {
        var group = new SingleActiveGroup("test");
        var sub   = new SlowDrainSubscription("sub1", TimeSpan.FromMilliseconds(1500));
        var store = new RecordingLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        await service.StopAsync(CancellationToken.None);

        sub.Drained.ShouldBeTrue();
        sub.SawCancellation.ShouldBeFalse("the lease is renewed throughout the drain, so the drain is never cut short");
        store.RenewTimes.Count(t => t > sub.DrainStartedAt && t < sub.DrainCompletedAt)
            .ShouldBeGreaterThan(1, "the lease is renewed continually while the drain is in progress");
        store.ReleaseCalls.ShouldBe(1);
    }

    [Test]
    [Timeout(10_000)]
    public async Task Lease_lost_mid_drain_cuts_the_wait_short() {
        var group = new SingleActiveGroup("test");
        var store = new LosingLeaseProvider();
        var sub   = new UnsubscribeProbeSubscription("sub1") {
            BlockOnUnsubscribe = true,
            // Flipped from inside Unsubscribe, which starts only after the hold loop has exited, so no
            // hold-phase renew can observe the flag — the loss is deterministic mid-drain.
            OnUnsubscribeStart = () => store.LoseOnRenew = true
        };

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        await service.StopAsync(CancellationToken.None);

        sub.SawCancellation.ShouldBeTrue("a lease lost mid-drain cuts the wait short instead of hanging on the drain");
        store.ReleaseCalls.ShouldBe(0, "a lease lost mid-drain is left to lapse, not released into an incomplete drain");
    }

    [Test]
    [Timeout(10_000)]
    public async Task Stop_timeout_cuts_the_wait_and_leaves_the_lease_to_lapse() {
        var group = new SingleActiveGroup("test");
        var sub   = new UnsubscribeProbeSubscription("sub1") { BlockOnUnsubscribe = true };
        var store = new RecordingLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(services => services.AddSingleton<ILeaseProvider>(store), TimeSpan.FromMilliseconds(200));
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        await service.StopAsync(CancellationToken.None);

        sub.SawCancellation.ShouldBeTrue("the stop timeout cuts the drain wait short");
        store.ReleaseCalls.ShouldBe(0, "a timed-out drain leaves the lease to lapse instead of releasing it");
    }

    [Test]
    public async Task Terminal_subscription_failure_stops_the_group_releases_the_lease_and_retries() {
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.Subscribed.Task.IsCompleted, "subscription started");

        sub.Terminate();

        await WaitFor(() => sub.UnsubscribeCalls >= 1, "a terminal failure stops the group's subscriptions");
        await WaitFor(() => store.ReleaseCalls >= 1, "the lease is released after teardown");
        await WaitFor(() => sub.SubscribeCalls >= 2, "the group retries acquisition and subscribes again");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Terminal_failure_during_startup_cancels_the_in_flight_connect() {
        var group = new SingleActiveGroup("test");
        var subA  = new FakeSubscription("subA");
        var subB  = new GatedSubscription("subB");
        var store = new FakeLeaseProvider();

        group.AddResolver(_ => subA);
        group.AddResolver(_ => subB);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => subA.Subscribed.Task.IsCompleted, "first subscription started");
        await WaitFor(() => subB.SubscribeCalls == 1, "second subscription is connecting");

        // subA drops terminally while subB is still inside its Subscribe call.
        subA.Terminate();

        await WaitFor(() => subB.SawCancellation, "a terminal failure mid-startup cancels the in-progress connect");
        subB.Completed.ShouldBeFalse("the gated subscription must not complete after a terminal failure");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Released_lease_is_taken_over_by_another_instance() {
        var groupA = new SingleActiveGroup("test");
        var groupB = new SingleActiveGroup("test");
        var subA   = new FakeSubscription("subA");
        var subB   = new FakeSubscription("subB");
        var store  = new SharedFakeLeaseProvider();

        groupA.AddResolver(_ => subA);
        groupB.AddResolver(_ => subB);

        using var sp = BuildProvider(store);
        var serviceA = CreateService(groupA, sp);
        var serviceB = CreateService(groupB, sp);

        await serviceA.StartAsync(CancellationToken.None);
        await WaitFor(() => subA.SubscribeCalls == 1, "first instance acquires and subscribes");

        await serviceB.StartAsync(CancellationToken.None);
        await WaitFor(() => store.AcquireCalls >= 2, "the holding instance keeps polling");

        subB.SubscribeCalls.ShouldBe(0, "second instance holds while the lease is taken");

        // A stops gracefully and releases the lease; B takes over on its next poll.
        await serviceA.StopAsync(CancellationToken.None);

        await WaitFor(() => subB.SubscribeCalls == 1, "after release, the holding instance takes over and subscribes");

        await serviceB.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Start_without_lease_store_fails_loudly() {
        var group = new SingleActiveGroup("test");
        group.AddResolver(_ => new FakeSubscription("sub1"));

        // No ILeaseProvider registered anywhere — not global, not keyed.
        var services = new ServiceCollection();
        services.Configure<SingleActiveOptions>(o => { o.RenewInterval = Fast; o.RetryInterval = Fast; });
        await using var sp = services.BuildServiceProvider();

        var service = CreateService(group, sp);

        var exception = await Should.ThrowAsync<InvalidOperationException>(() => service.StartAsync(CancellationToken.None));
        exception.Message.ShouldContain("no lease provider configured");
        exception.Message.ShouldContain("AddLeaseProvider");
    }

    [Test]
    public async Task Per_group_lease_store_takes_precedence_over_the_global_default() {
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1");
        var global = new FakeLeaseProvider();
        var keyed  = new FakeLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(services => {
            services.AddSingleton<ILeaseProvider>(global);
            services.AddKeyedSingleton<ILeaseProvider>(group.GroupName, keyed);
        });
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.SubscribeCalls == 1, "subscription starts once the lease is acquired");

        keyed.AcquireCalls.ShouldBeGreaterThanOrEqualTo(1, "the per-group store serves the group");
        global.AcquireCalls.ShouldBe(0, "the global default is not used when a per-group store exists");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Per_group_lease_store_is_used_without_a_global_default() {
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var keyed = new FakeLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(services => services.AddKeyedSingleton<ILeaseProvider>(group.GroupName, keyed));
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => sub.SubscribeCalls == 1, "subscription starts once the lease is acquired");

        keyed.AcquireCalls.ShouldBeGreaterThanOrEqualTo(1);

        await service.StopAsync(CancellationToken.None);
    }

    class FakeSubscription(string id) : IMessageSubscription {
        public string SubscriptionId { get; } = id;
        public int SubscribeCalls;
        public int UnsubscribeCalls;
        public int FailNextSubscribes;
        public bool AlwaysFail;

        // Completes after onSubscribed returns, so _onDropped is stored and the health report is in.
        // SubscribeCalls alone is not a readiness signal — it increments before either happens.
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        OnDropped? _onDropped;

        public void Terminate() => _onDropped?.Invoke(SubscriptionId, DropReason.Terminal, new InvalidOperationException("terminal failure"));

        public ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken) {
            SubscribeCalls++;
            _onDropped = onDropped;

            var shouldFail = AlwaysFail || FailNextSubscribes > 0;

            if (FailNextSubscribes > 0) FailNextSubscribes--;

            if (shouldFail) throw new InvalidOperationException("initial connect failed");

            onSubscribed(SubscriptionId);
            Subscribed.TrySetResult();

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
        public Action? OnUnsubscribeStart;

        public ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken) {
            SubscribeCalls++;
            onSubscribed(SubscriptionId);

            return default;
        }

        public async ValueTask Unsubscribe(OnUnsubscribed onUnsubscribed, CancellationToken cancellationToken) {
            UnsubscribeCalls++;
            TokenCanBeCanceled = cancellationToken.CanBeCanceled;
            OnUnsubscribeStart?.Invoke();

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

    class FakeLeaseProvider : ILeaseProvider {
        public bool     AcquireSucceeds = true;
        public bool     RenewSucceeds   = true;
        public int      AcquireCalls;
        public int      RenewCalls;
        public int      ReleaseCalls;
        public TimeSpan LastAcquireTtl;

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
    class SharedFakeLeaseProvider : ILeaseProvider {
        string?  _holder;
        TimeSpan _ttl;

        public int AcquireCalls;

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
            AcquireCalls++;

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

    // Drains for a fixed time inside Unsubscribe, recording whether the teardown token cancelled it.
    class SlowDrainSubscription(string id, TimeSpan drainTime) : IMessageSubscription {
        public string SubscriptionId { get; } = id;
        public int  SubscribeCalls;
        public bool Drained;
        public bool SawCancellation;
        public DateTimeOffset DrainStartedAt;
        public DateTimeOffset DrainCompletedAt;

        public ValueTask Subscribe(OnSubscribed onSubscribed, OnDropped onDropped, CancellationToken cancellationToken) {
            SubscribeCalls++;
            onSubscribed(SubscriptionId);

            return default;
        }

        public async ValueTask Unsubscribe(OnUnsubscribed onUnsubscribed, CancellationToken cancellationToken) {
            DrainStartedAt = DateTimeOffset.UtcNow;

            try {
                await Task.Delay(drainTime, cancellationToken);
                Drained = true;
            } catch (OperationCanceledException) {
                SawCancellation = true;
                throw;
            }

            DrainCompletedAt = DateTimeOffset.UtcNow;
            onUnsubscribed(SubscriptionId);
        }
    }

    // Records every renew and release; renews extend the lease by a fixed period.
    class RecordingLeaseProvider : ILeaseProvider {
        public int ReleaseCalls;
        public List<DateTimeOffset> RenewTimes { get; } = [];

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken)
            => new(new Lease(leaseId, "token", DateTimeOffset.UtcNow + ttl));

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
            RenewTimes.Add(DateTimeOffset.UtcNow);

            return new(lease with { ExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15) });
        }

        public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
            ReleaseCalls++;

            return default;
        }
    }

    // Renews succeed until the test flips LoseOnRenew, exercising the mid-drain loss path.
    class LosingLeaseProvider : ILeaseProvider {
        public bool LoseOnRenew;
        public int ReleaseCalls;

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken)
            => new(new Lease(leaseId, "token", DateTimeOffset.UtcNow + ttl));

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken)
            => new(LoseOnRenew ? null : lease with { ExpiresAt = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15) });

        public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
            ReleaseCalls++;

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
