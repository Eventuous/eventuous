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
        var (lease, renew, retry, stop, cbDelay) = Effective(new SingleActiveOptions());

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(SingleActiveOptions.DefaultRetryInterval);
        stop.ShouldBe(SingleActiveOptions.DefaultStopTimeout);
        cbDelay.ShouldBe(SingleActiveOptions.DefaultCircuitBreakerDelay);
    }

    [Test]
    [MethodDataSource(nameof(LeaseDurationCases))]
    public void Lease_duration_outside_the_supported_range_is_clamped(TimeSpan input, TimeSpan expected) {
        var (actual, _, _, _, _) = Effective(new SingleActiveOptions { LeaseDuration = input });

        actual.ShouldBe(expected);
    }

    [Test]
    [MethodDataSource(nameof(RenewIntervalCases))]
    public void Renew_interval_outside_the_supported_range_is_clamped(TimeSpan input, TimeSpan expected) {
        var (_, actual, _, _, _) = Effective(new SingleActiveOptions { RenewInterval = input });

        actual.ShouldBe(expected);
    }

    [Test]
    [MethodDataSource(nameof(RetryIntervalCases))]
    public void Retry_interval_outside_the_supported_range_is_clamped_to_the_default(TimeSpan input, TimeSpan expected) {
        var (_, _, actual, _, _) = Effective(new SingleActiveOptions { RetryInterval = input });

        actual.ShouldBe(expected);
    }

    [Test]
    [MethodDataSource(nameof(StopTimeoutCases))]
    public void Stop_timeout_outside_the_supported_range_is_clamped_to_the_default(TimeSpan input, TimeSpan expected) {
        var (_, _, _, actual, _) = Effective(new SingleActiveOptions { StopTimeout = input });

        actual.ShouldBe(expected);
    }

    [Test]
    [MethodDataSource(nameof(CircuitBreakerDelayCases))]
    public void Circuit_breaker_delay_outside_the_supported_range_is_clamped_to_the_default(TimeSpan input, TimeSpan expected) {
        var (_, _, _, _, actual) = Effective(new SingleActiveOptions { CircuitBreakerDelay = input });

        actual.ShouldBe(expected);
    }

    [Test]
    public void Clamped_lease_duration_drives_the_renew_clamp() {
        var (lease, renew, _, _, _) = Effective(new SingleActiveOptions { LeaseDuration = TimeSpan.FromSeconds(1), RenewInterval = TimeSpan.FromSeconds(6) });

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Valid_intervals_pass_through_unchanged() {
        var (lease, renew, retry, stop, cbDelay) = Effective(new SingleActiveOptions {
            LeaseDuration       = TimeSpan.FromSeconds(30),
            RenewInterval       = TimeSpan.FromSeconds(5),
            RetryInterval       = TimeSpan.FromSeconds(7),
            StopTimeout         = TimeSpan.FromSeconds(45),
            CircuitBreakerDelay = TimeSpan.FromMinutes(2)
        });

        lease.ShouldBe(TimeSpan.FromSeconds(30));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
        retry.ShouldBe(TimeSpan.FromSeconds(7));
        stop.ShouldBe(TimeSpan.FromSeconds(45));
        cbDelay.ShouldBe(TimeSpan.FromMinutes(2));
    }

    public static IEnumerable<Func<(TimeSpan Input, TimeSpan Expected)>> LeaseDurationCases() {
        yield return () => (TimeSpan.FromSeconds(1), SingleActiveOptions.MinLeaseDuration);
        yield return () => (TimeSpan.FromMinutes(10), SingleActiveOptions.MaxLeaseDuration);
    }

    public static IEnumerable<Func<(TimeSpan Input, TimeSpan Expected)>> RenewIntervalCases() {
        var expected = SingleActiveOptions.MaxRenewInterval(TimeSpan.FromSeconds(15));

        yield return () => (TimeSpan.FromSeconds(60), expected);
        yield return () => (TimeSpan.Zero, expected);
        yield return () => (TimeSpan.FromSeconds(-1), expected);
    }

    public static IEnumerable<Func<(TimeSpan Input, TimeSpan Expected)>> RetryIntervalCases() {
        yield return () => (TimeSpan.Zero, SingleActiveOptions.DefaultRetryInterval);
        yield return () => (TimeSpan.FromSeconds(-1), SingleActiveOptions.DefaultRetryInterval);
        yield return () => (Timeout.InfiniteTimeSpan, SingleActiveOptions.DefaultRetryInterval);
        yield return () => (SingleActiveOptions.MaxRetryInterval + TimeSpan.FromMinutes(1), SingleActiveOptions.DefaultRetryInterval);
        yield return () => (SingleActiveOptions.MaxRetryInterval, SingleActiveOptions.MaxRetryInterval);
    }

    public static IEnumerable<Func<(TimeSpan Input, TimeSpan Expected)>> StopTimeoutCases() {
        yield return () => (TimeSpan.Zero, SingleActiveOptions.DefaultStopTimeout);
        yield return () => (TimeSpan.FromSeconds(-1), SingleActiveOptions.DefaultStopTimeout);
        yield return () => (Timeout.InfiniteTimeSpan, SingleActiveOptions.DefaultStopTimeout);
        yield return () => (SingleActiveOptions.MaxStopTimeout + TimeSpan.FromMinutes(1), SingleActiveOptions.DefaultStopTimeout);
        yield return () => (SingleActiveOptions.MaxStopTimeout, SingleActiveOptions.MaxStopTimeout);
    }

    public static IEnumerable<Func<(TimeSpan Input, TimeSpan Expected)>> CircuitBreakerDelayCases() {
        yield return () => (TimeSpan.Zero, SingleActiveOptions.DefaultCircuitBreakerDelay);
        yield return () => (TimeSpan.FromSeconds(-1), SingleActiveOptions.DefaultCircuitBreakerDelay);
        yield return () => (SingleActiveOptions.MaxCircuitBreakerDelay + TimeSpan.FromMinutes(1), SingleActiveOptions.DefaultCircuitBreakerDelay);
        yield return () => (SingleActiveOptions.MaxCircuitBreakerDelay, SingleActiveOptions.MaxCircuitBreakerDelay);
    }
}
