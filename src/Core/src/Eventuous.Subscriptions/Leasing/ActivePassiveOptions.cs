// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.Leasing;

/// <summary>
/// Options for active-passive groups, shared by all groups in the process. Configure globally via
/// <c>services.Configure&lt;ActivePassiveOptions&gt;(...)</c>, like other Eventuous options.
/// </summary>
[PublicAPI]
public class ActivePassiveOptions {
    /// <summary>
    /// The minimum accepted <see cref="LeaseDuration"/>; shorter values are clamped with a warning.
    /// Below it, backends with coarse time precision can't honor the expiry reliably.
    /// </summary>
    public static readonly TimeSpan MinLeaseDuration = TimeSpan.FromSeconds(5);

    /// <summary>
    /// The maximum accepted <see cref="RenewInterval"/> for a lease duration: a third of it, so one
    /// missed renew doesn't immediately lose the lease.
    /// </summary>
    public static TimeSpan MaxRenewInterval(TimeSpan leaseDuration) => leaseDuration / 3;

    /// <summary>
    /// How long a lease stays valid without renewal. On crash, this is the failover detection latency.
    /// Default is 15 seconds; values below <see cref="MinLeaseDuration"/> are clamped with a warning.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often the active instance renews its lease. Default is 5 seconds.
    /// </summary>
    public TimeSpan RenewInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often a holding instance retries acquiring the lease. Default is 2 seconds.
    /// </summary>
    public TimeSpan RetryInterval { get; set; } = TimeSpan.FromSeconds(2);
}
