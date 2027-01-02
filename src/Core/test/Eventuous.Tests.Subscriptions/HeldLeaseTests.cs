// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.SingleActive;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class HeldLeaseTests {
    static readonly TimeSpan Fast = TimeSpan.FromMilliseconds(50);
    static readonly TimeSpan TestLeaseDuration = TimeSpan.FromSeconds(15);

    // The budget left when the delayed renewal starts. It runs on real time (CancelAfter) while the renewal
    // loop starts on a thread-pool thread, so it must stay well above any scheduling delay under load —
    // otherwise the budget expires before Renew is ever called and the renewal never starts.
    static readonly TimeSpan DelayedRenewalRemainingBudget = TimeSpan.FromSeconds(2);

    static async Task<HeldLease> AcquireLease(ILeaseProvider store, TimeProvider? timeProvider = null, CancellationToken ct = default) {
        var held = await HeldLease.Acquire(
            store, "test", TestLeaseDuration, Fast, timeProvider, cancellationToken: ct
        );

        return held ?? throw new InvalidOperationException("Expected to acquire the lease");
    }

    [Test]
    public async Task Acquire_returns_null_when_the_lease_is_held_elsewhere(CancellationToken ct) {
        var store = new FakeLeaseProvider { AcquireSucceeds = false };

        var held = await HeldLease.Acquire(store, "test", TestLeaseDuration, Fast, cancellationToken: ct);

        held.ShouldBeNull();
        store.AcquireCalls.ShouldBe(1);
    }

    [Test]
    [Timeout(5_000)]
    public async Task Successful_renewals_extend_the_budget_beyond_the_original_acquisition_deadline(CancellationToken ct) {
        var time  = new FakeTimeProvider();
        var store = new PendingRenewLeaseProvider(time, TimeSpan.Zero, TimeSpan.FromSeconds(6)) { DelayRenewals = false };

        await using var held = await AcquireLease(store, time, ct);

        await Wait.Until(() => store.RenewCalls >= 3, "several renewals should complete");

        time.Elapsed.ShouldBeGreaterThan(TestLeaseDuration);
        held.StopRequired.ShouldBeFalse("successful renewals must extend the ownership budget");
        held.RenewalFaulted.ShouldBeFalse("successful renewals are not provider failures");
    }

    [Test]
    [Timeout(5_000)]
    public async Task Null_renewal_requires_the_holder_to_stop(CancellationToken ct) {
        var store = new FakeLeaseProvider { RenewSucceeds = false };

        await using var held = await AcquireLease(store, ct: ct);

        await Wait.Until(() => held.StopRequired, "a null renewal must require the holder to stop");
        held.RenewalError.ShouldBeNull("a null renewal is confirmed loss, not a provider exception");
        held.RenewalFaulted.ShouldBeFalse("a null renewal is confirmed loss, not a provider exception");
    }

    [Test]
    [Timeout(5_000)]
    public async Task Renewal_exception_is_recorded_and_requires_the_holder_to_stop(CancellationToken ct) {
        var error = new InvalidOperationException("renew failed");
        var store = new FakeLeaseProvider { RenewException = error };

        await using var held = await AcquireLease(store, ct: ct);

        await Wait.Until(() => held.StopRequired, "a renewal exception must stop the renewal loop");
        held.RenewalFaulted.ShouldBeTrue("a provider exception is a renewal fault");
        held.RenewalError.ShouldBeSameAs(error);
    }

    [Test]
    [Timeout(30_000)]
    public async Task Late_renewal_does_not_reverse_lease_loss(CancellationToken ct) {
        var time  = new FakeTimeProvider();
        var store = new PendingRenewLeaseProvider(time, TestLeaseDuration - DelayedRenewalRemainingBudget);

        await using var held = await AcquireLease(store, time, ct);

        try {
            await Wait.Until(() => store.RenewStarted.Task.IsCompleted, "the first renewal should be pending");
            await Wait.Until(() => held.StopRequired, "the lease budget must bound the pending renewal");

            store.CompleteRenewal();
            await Task.Delay(100);

            held.StopRequired.ShouldBeTrue("a late renewal must not reverse lease loss");
            held.RenewalError.ShouldBeNull("a local deadline is not a provider exception");
            held.RenewalFaulted.ShouldBeFalse("a local deadline is not a provider exception");
        } finally {
            store.CompleteRenewal();
        }
    }

    [Test]
    [Timeout(5_000)]
    public async Task DisposeAsync_stops_renewal_without_releasing_the_lease(CancellationToken ct) {
        var store = new FakeLeaseProvider();

        await using var held = await AcquireLease(store, ct: ct);

        await Wait.Until(() => store.RenewCalls >= 1, "the background renewal loop should start");

        await held.DisposeAsync();
        await held.DisposeAsync();

        store.ReleaseCalls.ShouldBe(0, "disposal leaves the lease to lapse");

        var renewCalls = store.RenewCalls;
        await Task.Delay(100);
        store.RenewCalls.ShouldBe(renewCalls, "disposal must stop the background renewal loop");
    }

    [Test]
    [Timeout(5_000)]
    public async Task ReleaseAsync_stops_renewal_and_releases_the_current_lease(CancellationToken ct) {
        var store = new FakeLeaseProvider();

        await using var held = await AcquireLease(store, ct: ct);

        await Wait.Until(() => store.RenewCalls >= 1, "the lease should be renewed before release");

        await held.ReleaseAsync();
        await held.ReleaseAsync();

        store.ReleaseCalls.ShouldBe(1, "concurrent and repeated release calls share one release");
        store.ReleasedToken.ShouldBe($"token-{store.RenewCalls}", "release must use the latest renewed lease token");

        var renewCalls = store.RenewCalls;
        await Task.Delay(100);
        store.RenewCalls.ShouldBe(renewCalls, "release must stop the background renewal loop");
    }
}
