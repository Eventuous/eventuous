// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Leasing;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

public class ActivePassiveIntervalsTests {
    static (TimeSpan LeaseDuration, TimeSpan RenewInterval) Effective(ActivePassiveOptions options)
        => ActivePassiveHostedService.EffectiveIntervals(options, null, "test");

    [Test]
    public void Min_lease_duration_is_5_seconds() {
        ActivePassiveOptions.MinLeaseDuration.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Max_renew_interval_is_a_third_of_the_lease_duration() {
        ActivePassiveOptions.MaxRenewInterval(TimeSpan.FromSeconds(15)).ShouldBe(TimeSpan.FromSeconds(5));
        ActivePassiveOptions.MaxRenewInterval(TimeSpan.FromSeconds(30)).ShouldBe(TimeSpan.FromSeconds(10));
    }

    [Test]
    public void Defaults_pass_through_unchanged() {
        var (lease, renew) = Effective(new ActivePassiveOptions());

        lease.ShouldBe(TimeSpan.FromSeconds(15));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Below_minimum_lease_duration_is_clamped() {
        var (lease, _) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(1) });

        lease.ShouldBe(ActivePassiveOptions.MinLeaseDuration);
    }

    [Test]
    public void Renew_interval_above_a_third_of_lease_duration_is_clamped() {
        var (_, renew) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(15), RenewInterval = TimeSpan.FromSeconds(60) });

        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Non_positive_renew_interval_is_clamped() {
        var (_, renewZero) = Effective(new ActivePassiveOptions { RenewInterval = TimeSpan.Zero });
        var (_, renewNegative) = Effective(new ActivePassiveOptions { RenewInterval = TimeSpan.FromSeconds(-1) });

        renewZero.ShouldBe(TimeSpan.FromSeconds(5));
        renewNegative.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Valid_renew_interval_passes_through_unchanged() {
        var (lease, renew) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(30), RenewInterval = TimeSpan.FromSeconds(5) });

        lease.ShouldBe(TimeSpan.FromSeconds(30));
        renew.ShouldBe(TimeSpan.FromSeconds(5));
    }

    [Test]
    public void Clamped_lease_duration_drives_the_renew_clamp() {
        // 1s lease clamps to 5s, so the max renew interval becomes 5s/3, and a 5s renew clamps to that.
        var (lease, renew) = Effective(new ActivePassiveOptions { LeaseDuration = TimeSpan.FromSeconds(1), RenewInterval = TimeSpan.FromSeconds(5) });

        lease.ShouldBe(TimeSpan.FromSeconds(5));
        renew.ShouldBe(TimeSpan.FromSeconds(5) / 3);
    }
}
