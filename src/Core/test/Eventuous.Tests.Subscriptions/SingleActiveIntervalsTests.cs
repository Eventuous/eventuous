// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.SingleActive;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class SingleActiveIntervalsTests {
    static SingleActiveIntervals Effective(SingleActiveOptions options)
        => SingleActiveIntervals.From(options, null, "test");

    [Test]
    public void Defaults_pass_through_unchanged() {
        var (lease, renew, retry, stop, maxFailures, cbDelay) = Effective(new SingleActiveOptions());

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(SingleActiveOptions.DefaultRetryInterval);
        stop.ShouldBe(SingleActiveOptions.DefaultStopTimeout);
        maxFailures.ShouldBe(SingleActiveOptions.DefaultMaxConsecutiveFailures);
        cbDelay.ShouldBe(SingleActiveOptions.DefaultCircuitBreakerDelay);
    }

    [Test]
    public void Lease_duration_outside_the_supported_range_is_clamped() {
        var (belowMin, _, _, _, _, _) = Effective(new SingleActiveOptions { LeaseDuration = TimeSpan.FromSeconds(1) });
        var (aboveMax, _, _, _, _, _) = Effective(new SingleActiveOptions { LeaseDuration = TimeSpan.FromMinutes(10) });

        belowMin.ShouldBe(SingleActiveOptions.MinLeaseDuration);
        aboveMax.ShouldBe(SingleActiveOptions.MaxLeaseDuration);
    }

    [Test]
    public void Renew_interval_outside_the_supported_range_is_clamped() {
        var expected = SingleActiveOptions.MaxRenewInterval(TimeSpan.FromSeconds(15));

        var (_, tooLong, _, _, _, _)  = Effective(new SingleActiveOptions { RenewInterval = TimeSpan.FromSeconds(60) });
        var (_, zero, _, _, _, _)     = Effective(new SingleActiveOptions { RenewInterval = TimeSpan.Zero });
        var (_, negative, _, _, _, _) = Effective(new SingleActiveOptions { RenewInterval = TimeSpan.FromSeconds(-1) });

        tooLong.ShouldBe(expected);
        zero.ShouldBe(expected);
        negative.ShouldBe(expected);
    }

    [Test]
    public void Retry_interval_outside_the_supported_range_is_clamped_to_the_default() {
        var (_, _, zero, _, _, _)     = Effective(new SingleActiveOptions { RetryInterval = TimeSpan.Zero });
        var (_, _, negative, _, _, _) = Effective(new SingleActiveOptions { RetryInterval = TimeSpan.FromSeconds(-1) });
        var (_, _, infinite, _, _, _) = Effective(new SingleActiveOptions { RetryInterval = Timeout.InfiniteTimeSpan });
        var (_, _, tooLong, _, _, _)  = Effective(new SingleActiveOptions { RetryInterval = SingleActiveOptions.MaxRetryInterval + TimeSpan.FromMinutes(1) });
        var (_, _, atMax, _, _, _)    = Effective(new SingleActiveOptions { RetryInterval = SingleActiveOptions.MaxRetryInterval });

        zero.ShouldBe(SingleActiveOptions.DefaultRetryInterval);
        negative.ShouldBe(SingleActiveOptions.DefaultRetryInterval);
        infinite.ShouldBe(SingleActiveOptions.DefaultRetryInterval);
        tooLong.ShouldBe(SingleActiveOptions.DefaultRetryInterval);
        atMax.ShouldBe(SingleActiveOptions.MaxRetryInterval, "the boundary value itself passes through");
    }

    [Test]
    public void Stop_timeout_outside_the_supported_range_is_clamped_to_the_default() {
        var (_, _, _, zero, _, _)     = Effective(new SingleActiveOptions { StopTimeout = TimeSpan.Zero });
        var (_, _, _, negative, _, _) = Effective(new SingleActiveOptions { StopTimeout = TimeSpan.FromSeconds(-1) });
        var (_, _, _, infinite, _, _) = Effective(new SingleActiveOptions { StopTimeout = Timeout.InfiniteTimeSpan });
        var (_, _, _, tooLong, _, _)  = Effective(new SingleActiveOptions { StopTimeout = SingleActiveOptions.MaxStopTimeout + TimeSpan.FromMinutes(1) });
        var (_, _, _, atMax, _, _)    = Effective(new SingleActiveOptions { StopTimeout = SingleActiveOptions.MaxStopTimeout });

        zero.ShouldBe(SingleActiveOptions.DefaultStopTimeout);
        negative.ShouldBe(SingleActiveOptions.DefaultStopTimeout);
        infinite.ShouldBe(SingleActiveOptions.DefaultStopTimeout);
        tooLong.ShouldBe(SingleActiveOptions.DefaultStopTimeout);
        atMax.ShouldBe(SingleActiveOptions.MaxStopTimeout, "the boundary value itself passes through");
    }

    [Test]
    public void Circuit_breaker_delay_outside_the_supported_range_is_clamped_to_the_default() {
        var (_, _, _, _, _, zero)     = Effective(new SingleActiveOptions { CircuitBreakerDelay = TimeSpan.Zero });
        var (_, _, _, _, _, negative) = Effective(new SingleActiveOptions { CircuitBreakerDelay = TimeSpan.FromSeconds(-1) });
        var (_, _, _, _, _, tooLong)  = Effective(new SingleActiveOptions { CircuitBreakerDelay = SingleActiveOptions.MaxCircuitBreakerDelay + TimeSpan.FromMinutes(1) });
        var (_, _, _, _, _, atMax)    = Effective(new SingleActiveOptions { CircuitBreakerDelay = SingleActiveOptions.MaxCircuitBreakerDelay });

        zero.ShouldBe(SingleActiveOptions.DefaultCircuitBreakerDelay);
        negative.ShouldBe(SingleActiveOptions.DefaultCircuitBreakerDelay);
        tooLong.ShouldBe(SingleActiveOptions.DefaultCircuitBreakerDelay);
        atMax.ShouldBe(SingleActiveOptions.MaxCircuitBreakerDelay, "the boundary value itself passes through");
    }

    [Test]
    public void Max_consecutive_failures_passes_through_unchanged() {
        Effective(new SingleActiveOptions { MaxConsecutiveFailures = 0 }).MaxConsecutiveFailures.ShouldBe(0);
        Effective(new SingleActiveOptions { MaxConsecutiveFailures = -1 }).MaxConsecutiveFailures.ShouldBe(-1);
        Effective(new SingleActiveOptions { MaxConsecutiveFailures = 42 }).MaxConsecutiveFailures.ShouldBe(42);
    }

    [Test]
    public void Clamped_lease_duration_drives_the_renew_clamp() {
        // 1s lease clamps to 15s, so the max renew interval becomes 5s, and a 6s renew clamps to that.
        var (lease, renew, _, _, _, _) = Effective(new SingleActiveOptions { LeaseDuration = TimeSpan.FromSeconds(1), RenewInterval = TimeSpan.FromSeconds(6) });

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Valid_intervals_pass_through_unchanged() {
        var (lease, renew, retry, stop, maxFailures, cbDelay) = Effective(new SingleActiveOptions {
            LeaseDuration         = TimeSpan.FromSeconds(30),
            RenewInterval         = TimeSpan.FromSeconds(5),
            RetryInterval         = TimeSpan.FromSeconds(7),
            StopTimeout           = TimeSpan.FromSeconds(45),
            MaxConsecutiveFailures = 3,
            CircuitBreakerDelay   = TimeSpan.FromMinutes(2)
        });

        lease.ShouldBe(TimeSpan.FromSeconds(30));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(TimeSpan.FromSeconds(7));
        stop.ShouldBe(TimeSpan.FromSeconds(45));
        maxFailures.ShouldBe(3);
        cbDelay.ShouldBe(TimeSpan.FromMinutes(2));
    }
}
