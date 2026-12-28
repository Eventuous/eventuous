// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Leasing;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class ActivePassiveIntervalsTests {
    static ActivePassiveIntervals Effective(ActivePassiveOptions options)
        => ActivePassiveIntervals.From(options, null, "test");

    [Test]
    public void Defaults_pass_through_unchanged() {
        var (lease, renew, retry, stop) = Effective(new ActivePassiveOptions());

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
        stop.ShouldBe(ActivePassiveOptions.DefaultStopTimeout);
    }

    [Test]
    public void Lease_duration_outside_the_supported_range_is_clamped() {
        var (belowMin, _, _, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(1) });
        var (aboveMax, _, _, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromMinutes(10) });

        belowMin.ShouldBe(ActivePassiveOptions.MinLeaseDuration);
        aboveMax.ShouldBe(ActivePassiveOptions.MaxLeaseDuration);
    }

    [Test]
    public void Renew_interval_outside_the_supported_range_is_clamped() {
        var expected = ActivePassiveOptions.MaxRenewInterval(TimeSpan.FromSeconds(15));

        var (_, tooLong, _, _)  = Effective(new ActivePassiveOptions { RenewInterval = TimeSpan.FromSeconds(60) });
        var (_, zero, _, _)     = Effective(new ActivePassiveOptions { RenewInterval = TimeSpan.Zero });
        var (_, negative, _, _) = Effective(new ActivePassiveOptions { RenewInterval = TimeSpan.FromSeconds(-1) });

        tooLong.ShouldBe(expected);
        zero.ShouldBe(expected);
        negative.ShouldBe(expected);
    }

    [Test]
    public void Retry_interval_outside_the_supported_range_is_clamped_to_the_default() {
        var (_, _, zero, _)     = Effective(new ActivePassiveOptions { RetryInterval = TimeSpan.Zero });
        var (_, _, negative, _) = Effective(new ActivePassiveOptions { RetryInterval = TimeSpan.FromSeconds(-1) });
        var (_, _, infinite, _) = Effective(new ActivePassiveOptions { RetryInterval = Timeout.InfiniteTimeSpan });
        var (_, _, tooLong, _)  = Effective(new ActivePassiveOptions { RetryInterval = ActivePassiveOptions.MaxRetryInterval + TimeSpan.FromMinutes(1) });
        var (_, _, atMax, _)    = Effective(new ActivePassiveOptions { RetryInterval = ActivePassiveOptions.MaxRetryInterval });

        zero.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
        negative.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
        infinite.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
        tooLong.ShouldBe(ActivePassiveOptions.DefaultRetryInterval);
        atMax.ShouldBe(ActivePassiveOptions.MaxRetryInterval, "the boundary value itself passes through");
    }

    [Test]
    public void Stop_timeout_outside_the_supported_range_is_clamped_to_the_default() {
        var (_, _, _, zero)     = Effective(new ActivePassiveOptions { StopTimeout = TimeSpan.Zero });
        var (_, _, _, negative) = Effective(new ActivePassiveOptions { StopTimeout = TimeSpan.FromSeconds(-1) });
        var (_, _, _, infinite) = Effective(new ActivePassiveOptions { StopTimeout = Timeout.InfiniteTimeSpan });
        var (_, _, _, tooLong)  = Effective(new ActivePassiveOptions { StopTimeout = ActivePassiveOptions.MaxStopTimeout + TimeSpan.FromMinutes(1) });
        var (_, _, _, atMax)    = Effective(new ActivePassiveOptions { StopTimeout = ActivePassiveOptions.MaxStopTimeout });

        zero.ShouldBe(ActivePassiveOptions.DefaultStopTimeout);
        negative.ShouldBe(ActivePassiveOptions.DefaultStopTimeout);
        infinite.ShouldBe(ActivePassiveOptions.DefaultStopTimeout);
        tooLong.ShouldBe(ActivePassiveOptions.DefaultStopTimeout);
        atMax.ShouldBe(ActivePassiveOptions.MaxStopTimeout, "the boundary value itself passes through");
    }

    [Test]
    public void Clamped_lease_duration_drives_the_renew_clamp() {
        // 1s lease clamps to 15s, so the max renew interval becomes 5s, and a 6s renew clamps to that.
        var (lease, renew, _, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(1), RenewInterval = TimeSpan.FromSeconds(6) });

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Valid_intervals_pass_through_unchanged() {
        var (lease, renew, retry, stop) = Effective(new ActivePassiveOptions {
            LeaseDuration = TimeSpan.FromSeconds(30),
            RenewInterval = TimeSpan.FromSeconds(5),
            RetryInterval = TimeSpan.FromSeconds(7),
            StopTimeout   = TimeSpan.FromSeconds(45)
        });

        lease.ShouldBe(TimeSpan.FromSeconds(30));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(TimeSpan.FromSeconds(7));
        stop.ShouldBe(TimeSpan.FromSeconds(45));
    }
}
