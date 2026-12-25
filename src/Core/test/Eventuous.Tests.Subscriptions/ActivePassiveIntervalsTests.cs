// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Leasing;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class ActivePassiveIntervalsTests {
    static ActivePassiveIntervals Effective(ActivePassiveOptions options)
        => ActivePassiveIntervals.From(options, null, "test");

    [Test]
    public void Lease_duration_range_is_15_to_60_seconds() {
        ActivePassiveOptions.MinLeaseDuration.ShouldBe(TimeSpan.FromSeconds(15));
        ActivePassiveOptions.MaxLeaseDuration.ShouldBe(TimeSpan.FromSeconds(60));
    }

    [Test]
    public void Max_renew_interval_is_a_third_of_the_lease_duration() {
        ActivePassiveOptions.MaxRenewInterval(TimeSpan.FromSeconds(15)).ShouldBe(TimeSpan.FromSeconds(5));
        ActivePassiveOptions.MaxRenewInterval(TimeSpan.FromSeconds(30)).ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Test]
    public void Defaults_pass_through_unchanged() {
        var (lease, renew, retry) = Effective(new ActivePassiveOptions());

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
    }

    [Test]
    public void Below_minimum_lease_duration_is_clamped() {
        var (lease, _, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(1) });

        lease.ShouldBe(ActivePassiveOptions.MinLeaseDuration);
    }

    [Test]
    public void Above_maximum_lease_duration_is_clamped() {
        var (lease, _, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromMinutes(10) });

        lease.ShouldBe(ActivePassiveOptions.MaxLeaseDuration);
    }

    [Test]
    public void Renew_interval_above_a_third_of_lease_duration_is_clamped() {
        var (_, renew, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(15), RenewInterval = TimeSpan.FromSeconds(60) });

        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Non_positive_renew_interval_is_clamped() {
        var (_, renewZero, _) = Effective(new ActivePassiveOptions { RenewInterval = TimeSpan.Zero });
        var (_, renewNegative, _) = Effective(new ActivePassiveOptions { RenewInterval = TimeSpan.FromSeconds(-1) });

        renewZero.ShouldBe(TimeSpan.FromSeconds(5));
        renewNegative.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Valid_renew_interval_passes_through_unchanged() {
        var (lease, renew, retry) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(30), RenewInterval = TimeSpan.FromSeconds(5), RetryInterval = TimeSpan.FromSeconds(7) });

        lease.ShouldBe(TimeSpan.FromSeconds(30));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(TimeSpan.FromSeconds(7));
    }

    [Test]
    public void Clamped_lease_duration_drives_the_renew_clamp() {
        // 1s lease clamps to 15s, so the max renew interval becomes 5s, and a 6s renew clamps to that.
        var (lease, renew, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(1), RenewInterval = TimeSpan.FromSeconds(6) });

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Non_positive_retry_interval_is_clamped_to_the_default() {
        var (_, _, retryZero)     = Effective(new ActivePassiveOptions { RetryInterval = TimeSpan.Zero });
        var (_, _, retryNegative) = Effective(new ActivePassiveOptions { RetryInterval = TimeSpan.FromSeconds(-1) });
        var (_, _, retryInfinite) = Effective(new ActivePassiveOptions { RetryInterval = Timeout.InfiniteTimeSpan });

        retryZero.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
        retryNegative.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
        retryInfinite.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
    }

    [Test]
    public void Retry_interval_above_the_maximum_is_clamped_to_the_default() {
        var (_, _, retry) = Effective(new ActivePassiveOptions { RetryInterval = ActivePassiveOptions.MaxRetryInterval + TimeSpan.FromMinutes(1) });

        retry.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
    }

    [Test]
    public void Retry_interval_at_the_maximum_passes_through_and_stays_supported_by_task_delay() {
        // The cap sits far below Task.Delay's hard limit (~49.7 days), so anything that survives
        // the clamp is a delay Task.Delay accepts.
        ActivePassiveOptions.MaxRetryInterval.ShouldBeLessThan(TimeSpan.FromMilliseconds(uint.MaxValue - 1));

        var (_, _, retry) = Effective(new ActivePassiveOptions { RetryInterval = ActivePassiveOptions.MaxRetryInterval });

        retry.ShouldBe(ActivePassiveOptions.MaxRetryInterval, "the boundary value itself passes through");
    }
}
