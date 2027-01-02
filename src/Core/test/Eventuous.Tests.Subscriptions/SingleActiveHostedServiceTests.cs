// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.Filters;
using Eventuous.Subscriptions.SingleActive;
using Microsoft.Extensions.DependencyInjection;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class SingleActiveHostedServiceTests {
    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(50);
    static readonly TimeSpan TestLeaseDuration = TimeSpan.FromSeconds(15);
    static readonly TimeSpan LongRenewalDelay = TimeSpan.FromSeconds(5);

    static ServiceProvider BuildProvider(ILeaseProvider leaseProvider, TimeSpan? stopTimeout = null, TimeSpan? circuitBreakerDelay = null, TimeSpan? renewInterval = null)
        => BuildProvider(services => services.AddSingleton(leaseProvider), stopTimeout, circuitBreakerDelay, renewInterval);

    static ServiceProvider BuildProvider(Action<IServiceCollection> configureServices, TimeSpan? stopTimeout = null, TimeSpan? circuitBreakerDelay = null, TimeSpan? renewInterval = null) {
        var services = new ServiceCollection();
        services.Configure<SingleActiveOptions>(o => {
            o.LeaseDuration = TestLeaseDuration;
            o.RenewInterval = Fast;
            o.RetryInterval = Fast;

            if (stopTimeout is { } timeout) o.StopTimeout = timeout;
            if (circuitBreakerDelay is { } cbd) o.CircuitBreakerDelay = cbd;
            if (renewInterval is { } interval) o.RenewInterval = interval;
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
    public async Task Subscribe_failure_reports_unhealthy_and_yields_the_lease() {
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1") { FailNextSubscribes = 1 };
        var store  = new FakeLeaseProvider();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store, circuitBreakerDelay: TimeSpan.FromMilliseconds(200));
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        await WaitFor(() => health.Unhealthy.Contains("sub1"), "a Subscribe that throws is reported unhealthy even though OnDropped never fires");
        await WaitFor(() => store.ReleaseCalls >= 1, "a startup failure yields the lease");

        await WaitFor(() => sub.SubscribeCalls >= 2, "the group rejoins after cooldown and retries", timeoutMs: 3000);

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Persistent_subscribe_failure_yields_the_lease_and_cools_down() {
        var group  = new SingleActiveGroup("test");
        var sub    = new FakeSubscription("sub1") { AlwaysFail = true };
        var store  = new FakeLeaseProvider();
        var health = new FakeHealth();

        group.AddResolver(_ => sub);

        var cooldown = TimeSpan.FromMilliseconds(300);
        using var sp = BuildProvider(store, circuitBreakerDelay: cooldown);
        var service = CreateService(group, sp, health);

        await service.StartAsync(CancellationToken.None);

        // No immediate retry inside the active phase; rejoining follows the circuit-breaker cooldown.
        await WaitFor(() => store.ReleaseCalls >= 1, "a startup failure yields the lease");
        health.Unhealthy.ShouldContain("sub1", "a Subscribe that throws is reported unhealthy");
        await WaitFor(() => health.Removed.Contains("sub1"), "the circuit breaker clears health reports");

        await WaitFor(() => store.AcquireCalls >= 2, "the group rejoins after cooldown", timeoutMs: 3000);

        // Measured on the group's own timestamps, so test-thread scheduling can't shrink the window:
        // the re-acquire must come at least the cooldown after the release.
        var acquires = store.AcquireTimes.ToArray();
        var releases = store.ReleaseTimes.ToArray();

        (acquires[1] - releases[0]).ShouldBeGreaterThanOrEqualTo(
            cooldown - TimeSpan.FromMilliseconds(100), "no re-acquire during the circuit breaker cooldown"
        );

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
    [Timeout(5_000)]
    public async Task Renew_exception_uses_the_circuit_breaker_and_leaves_an_incomplete_drain_to_lapse(CancellationToken ct) {
        var group = new SingleActiveGroup("test");
        var sub   = new UnsubscribeProbeSubscription("sub1") { BlockOnUnsubscribe = true };
        var store = new FakeLeaseProvider { RenewException = new InvalidOperationException("renew failed") };

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store, circuitBreakerDelay: TimeSpan.FromMilliseconds(300));
        var service = CreateService(group, sp);

        await service.StartAsync(ct);

        await WaitFor(() => sub.SawCancellation, "a renewal error must cut the incomplete drain short", timeoutMs: 2_000);
        store.AcquireSucceeds = false;
        await Task.Delay(100);

        store.ReleaseCalls.ShouldBe(0, "a renewal error is not confirmed loss and must not release into an incomplete drain");

        var acquiresBeforeCooldown = store.AcquireCalls;
        await Task.Delay(100);

        store.AcquireCalls.ShouldBe(acquiresBeforeCooldown, "a renewal error must rejoin through the circuit breaker cooldown");
        await WaitFor(() => store.AcquireCalls > acquiresBeforeCooldown, "the group rejoins after cooldown", timeoutMs: 3000);

        await service.StopAsync(ct);
    }

    [Test]
    [Timeout(5_000)]
    public async Task Local_renewal_deadline_does_not_release_into_an_incomplete_drain(CancellationToken ct) {
        var time  = new FakeTimeProvider();
        var store = new PendingRenewLeaseProvider(time, TestLeaseDuration - TimeSpan.FromMilliseconds(200));
        await using var sub = new PendingDrainSubscription();
        var group = new SingleActiveGroup("test");

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = new SingleActiveHostedService(group, sp, time);

        await service.StartAsync(ct);

        try {
            await WaitFor(() => store.RenewStarted.Task.IsCompleted, "the backend renewal should be pending");
            store.AcquireSucceeds = false;

            await WaitFor(() => sub.DrainStarted.Task.IsCompleted, "the local deadline should stop the group", timeoutMs: 2_000);
            await Task.Delay(100, ct);

            store.BackendRenewed.ShouldBeTrue("the backend update succeeded while its response remained pending");
            store.RenewalResponseCompleted.ShouldBeFalse("the renewal response is still in flight");
            sub.DrainCompleted.Task.IsCompleted.ShouldBeFalse("the transport drain is still pending");
            store.ReleaseCalls.ShouldBe(0, "a local renewal deadline is not confirmed loss and must not release into an incomplete drain");

            sub.AllowDrain.TrySetResult();
            await WaitFor(() => store.ReleaseCalls == 1, "a clean drain after a local timeout must release the lease");
        } finally {
            store.AcquireSucceeds = false;
            store.CompleteRenewal();
            sub.AllowDrain.TrySetResult();
            await service.StopAsync(CancellationToken.None);
        }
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
    [Timeout(5_000)]
    public async Task Drain_completion_before_stop_timeout_releases_without_waiting_for_renewal_delay(CancellationToken ct) {
        var group = new SingleActiveGroup("test");
        var sub   = new SlowDrainSubscription("sub1", TimeSpan.FromMilliseconds(100));
        var store = new RecordingLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store, TimeSpan.FromSeconds(1), renewInterval: LongRenewalDelay);
        var service = CreateService(group, sp);

        await service.StartAsync(ct);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        var stopStartedAt = DateTime.UtcNow;
        await service.StopAsync(ct);
        var stopElapsed = DateTime.UtcNow - stopStartedAt;

        sub.Drained.ShouldBeTrue();
        store.ReleaseCalls.ShouldBe(1, "a drain completed before StopTimeout must release the lease");
        stopElapsed.ShouldBeLessThan(TimeSpan.FromMilliseconds(500), "a completed drain must not wait for the renewal delay or StopTimeout");
    }

    [Test]
    [Timeout(5_000)]
    public async Task Incomplete_drain_still_times_out_during_a_long_renewal_delay(CancellationToken ct) {
        var group = new SingleActiveGroup("test");
        var sub   = new UnsubscribeProbeSubscription("sub1") { BlockOnUnsubscribe = true };
        var store = new RecordingLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store, TimeSpan.FromMilliseconds(200), renewInterval: LongRenewalDelay);
        var service = CreateService(group, sp);

        await service.StartAsync(ct);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        await service.StopAsync(ct);

        sub.SawCancellation.ShouldBeTrue("an incomplete drain must retain StopTimeout protection");
        store.ReleaseCalls.ShouldBe(0, "a timed-out drain must leave the lease to lapse");
    }

    [Test]
    [Timeout(10_000)]
    public async Task Lease_lost_mid_drain_cuts_the_wait_short(CancellationToken ct) {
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

        await service.StartAsync(ct);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        await service.StopAsync(ct);

        sub.SawCancellation.ShouldBeTrue("a lease lost mid-drain cuts the wait short instead of hanging on the drain");
        store.ReleaseCalls.ShouldBe(0, "a lease lost mid-drain is left to lapse, not released into an incomplete drain");
    }

    [Test]
    public async Task Subscription_stop_yields_the_lease_and_cools_down() {
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseProvider();

        group.AddResolver(_ => sub);

        var cooldown = TimeSpan.FromMilliseconds(300);
        using var sp = BuildProvider(store, circuitBreakerDelay: cooldown);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.Subscribed.Task.IsCompleted, "subscription started");

        sub.Stop();

        // No immediate retry inside the active phase; rejoining follows the circuit-breaker cooldown.
        await WaitFor(() => sub.UnsubscribeCalls >= 1, "a subscription stop stops the group's subscriptions");
        await WaitFor(() => store.ReleaseCalls >= 1, "the group yields the lease");

        await WaitFor(() => store.AcquireCalls >= 2, "the group rejoins after cooldown", timeoutMs: 3000);

        var acquires = store.AcquireTimes.ToArray();
        var releases = store.ReleaseTimes.ToArray();

        (acquires[1] - releases[0]).ShouldBeGreaterThanOrEqualTo(
            cooldown - TimeSpan.FromMilliseconds(100), "no re-acquire during the circuit breaker cooldown"
        );

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Subscription_stop_during_startup_cancels_the_in_flight_connect() {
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

        // subA stops while subB is still inside its Subscribe call. OnDropped reports Terminal, the
        // hold ends, and teardown cancels subB's connect.
        subA.Stop();

        await WaitFor(() => subB.SawCancellation, "a subscription stop mid-startup cancels the in-progress connect");
        subB.Completed.ShouldBeFalse("the gated subscription must not complete after a subscription stop");

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Hosted_service_does_not_apply_group_MaxConsecutiveFailures_at_startup() {
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1");
        var store = new FakeLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        sub.MaxConsecutiveFailures.ShouldBe(
            SubscriptionOptions.DefaultMaxConsecutiveFailures,
            "group defaults are applied during registration, not by the hosted service"
        );

        await service.StopAsync(CancellationToken.None);
    }

    [Test]
    public async Task Hosted_service_preserves_per_subscription_MaxConsecutiveFailures() {
        var group = new SingleActiveGroup("test");
        var sub   = new FakeSubscription("sub1") { MaxConsecutiveFailures = 3 };
        var store = new FakeLeaseProvider();

        group.AddResolver(_ => sub);

        using var sp = BuildProvider(store);
        var service = CreateService(group, sp);

        await service.StartAsync(CancellationToken.None);
        await WaitFor(() => sub.SubscribeCalls == 1, "subscription started");

        sub.MaxConsecutiveFailures.ShouldBe(3, "the hosted service must not mutate the configured subscription value");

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

    sealed class PendingRenewLeaseProvider(FakeTimeProvider timeProvider, TimeSpan acquisitionElapsed) : ILeaseProvider {
        readonly TaskCompletionSource<Lease?> _renewal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        Lease? _lease;

        public TaskCompletionSource RenewStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool AcquireSucceeds = true;
        public bool BackendRenewed { get; private set; }
        public bool RenewalResponseCompleted => _renewal.Task.IsCompleted;
        public int  ReleaseCalls;

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
            if (!AcquireSucceeds) return new((Lease?)null);

            timeProvider.Advance(acquisitionElapsed);
            _lease = new Lease(leaseId, "token");

            return new(_lease);
        }

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
            // The backend update succeeds, but its response remains in flight and ignores cancellation.
            BackendRenewed = true;
            RenewStarted.TrySetResult();

            return new(_renewal.Task);
        }

        public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
            ReleaseCalls++;
            return default;
        }

        public void CompleteRenewal() => _renewal.TrySetResult(_lease);
    }

    record PendingDrainOptions : SubscriptionOptions;

    // Uses the real EventSubscription supervisor. Its disconnect callback represents a checkpoint flush
    // that can remain pending while the group decides whether the lease may be released.
    sealed class PendingDrainSubscription() : EventSubscription<PendingDrainOptions>(
        new() { SubscriptionId = "sub1", TeardownTimeout = TimeSpan.FromSeconds(5) },
        new ConsumePipe(),
        null,
        null
    ) {
        public TaskCompletionSource DrainStarted   { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource AllowDrain     { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource DrainCompleted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override ValueTask Connect(SubscriptionRun run) {
            run.OnDisconnect(async _ => {
                DrainStarted.TrySetResult();
                await AllowDrain.Task;
                DrainCompleted.TrySetResult();
            });

            return default;
        }
    }

    sealed class FakeTimeProvider : TimeProvider {
        long _timestamp;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => _timestamp;
        public void Advance(TimeSpan delay) => _timestamp += delay.Ticks;
    }

    class FakeSubscription(string id) : IMessageSubscription {
        public string SubscriptionId { get; } = id;
        public int SubscribeCalls;
        public int UnsubscribeCalls;
        public int FailNextSubscribes;
        public bool AlwaysFail;
        public int MaxConsecutiveFailures { get; set; }

        // Completes after onSubscribed returns, so _onDropped is stored and the health report is in.
        // SubscribeCalls alone is not a readiness signal — it increments before either happens.
        public TaskCompletionSource Subscribed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        OnDropped? _onDropped;

        // Simulates the supervisor loop dying: OnDropped fires with Terminal, which EventSubscription
        // reports in the supervisor's finally as the session retires.
        public void Stop() {
            _onDropped?.Invoke(SubscriptionId, DropReason.Terminal, new InvalidOperationException("supervisor loop died"));
        }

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
        public int  MaxConsecutiveFailures { get; set; }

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
        public int  MaxConsecutiveFailures { get; set; }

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
        public bool       AcquireSucceeds = true;
        public bool       RenewSucceeds   = true;
        public Exception? RenewException;
        public int        AcquireCalls;
        public int        RenewCalls;
        public int        ReleaseCalls;

        // Recorded by the group's own thread, so cooldown assertions don't depend on when the test
        // thread happens to observe them.
        public ConcurrentQueue<DateTimeOffset> AcquireTimes { get; } = new();
        public ConcurrentQueue<DateTimeOffset> ReleaseTimes { get; } = new();

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
            AcquireCalls++;
            AcquireTimes.Enqueue(DateTimeOffset.UtcNow);

            return new(AcquireSucceeds ? new Lease(leaseId, $"token-{AcquireCalls}") : null);
        }

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
            RenewCalls++;
            if (RenewException is not null) throw RenewException;

            return new(RenewSucceeds ? lease : null);
        }

        public ValueTask Release(Lease lease, CancellationToken cancellationToken) {
            ReleaseCalls++;
            ReleaseTimes.Enqueue(DateTimeOffset.UtcNow);

            return default;
        }
    }

    // Hands the lease to exactly one holder at a time; release frees it.
    class SharedFakeLeaseProvider : ILeaseProvider {
        string? _holder;

        public int AcquireCalls;

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken) {
            AcquireCalls++;

            if (_holder != null) return new((Lease?)null);

            _holder = $"token-{Guid.NewGuid():N}";

            return new(new Lease(leaseId, _holder));
        }

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken)
            => new(_holder == lease.Token ? lease : null);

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
        public int  MaxConsecutiveFailures { get; set; }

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

    // Records renew timestamps and the release count.
    class RecordingLeaseProvider : ILeaseProvider {
        public int ReleaseCalls;
        public List<DateTimeOffset> RenewTimes { get; } = [];

        public ValueTask<Lease?> TryAcquire(string leaseId, TimeSpan ttl, CancellationToken cancellationToken)
            => new(new Lease(leaseId, "token"));

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken) {
            RenewTimes.Add(DateTimeOffset.UtcNow);

            return new(lease);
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
            => new(new Lease(leaseId, "token"));

        public ValueTask<Lease?> Renew(Lease lease, CancellationToken cancellationToken)
            => new(LoseOnRenew ? null : lease);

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
