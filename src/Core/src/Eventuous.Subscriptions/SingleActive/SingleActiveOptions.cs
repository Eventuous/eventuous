// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.SingleActive;

/// <summary>
/// Options for single-active groups, shared by all groups in the process. Configure globally via
/// <c>services.Configure&lt;SingleActiveOptions&gt;(...)</c>, like other Eventuous options.
/// </summary>
[PublicAPI]
public class SingleActiveOptions {
    /// <summary>
    /// The minimum accepted <see cref="LeaseDuration"/>; shorter values are clamped with a warning.
    /// Matches the shortest fixed-duration native lease Azure Blob Storage supports; keeping every
    /// backend in the same range keeps failover latency comparable across lease providers.
    /// </summary>
    public static readonly TimeSpan MinLeaseDuration = TimeSpan.FromSeconds(15);

    /// <summary>
    /// The maximum accepted <see cref="LeaseDuration"/>; longer values are clamped with a warning.
    /// Matches the longest fixed-duration native lease Azure Blob Storage supports.
    /// </summary>
    public static readonly TimeSpan MaxLeaseDuration = TimeSpan.FromSeconds(60);

    /// <summary>
    /// The maximum accepted <see cref="RenewInterval"/> for a lease duration: a third of it, so one
    /// missed renew doesn't immediately lose the lease.
    /// </summary>
    public static TimeSpan MaxRenewInterval(TimeSpan leaseDuration) => leaseDuration / 3;

    /// <summary>
    /// The maximum accepted <see cref="RetryInterval"/>; larger values are treated as configuration
    /// mistakes and replaced with <see cref="DefaultRetryInterval"/>.
    /// </summary>
    public static readonly TimeSpan MaxRetryInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Default for <see cref="RetryInterval"/>, and the fallback when it is set to an unsupported value.
    /// </summary>
    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The maximum accepted <see cref="StopTimeout"/>; larger values are treated as configuration
    /// mistakes and replaced with <see cref="DefaultStopTimeout"/>.
    /// </summary>
    public static readonly TimeSpan MaxStopTimeout = TimeSpan.FromHours(1);

    /// <summary>Default for <see cref="StopTimeout"/>, and the fallback when it is set to an unsupported value.</summary>
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Default for <see cref="MaxConsecutiveFailures"/>.</summary>
    public const int DefaultMaxConsecutiveFailures = 5;

    /// <summary>Default for <see cref="CircuitBreakerDelay"/>, and the fallback when it is set to an unsupported value.</summary>
    public static readonly TimeSpan DefaultCircuitBreakerDelay = TimeSpan.FromMinutes(4);

    /// <summary>
    /// The maximum accepted <see cref="CircuitBreakerDelay"/>; larger values are treated as configuration
    /// mistakes and replaced with <see cref="DefaultCircuitBreakerDelay"/>.
    /// </summary>
    public static readonly TimeSpan MaxCircuitBreakerDelay = TimeSpan.FromHours(1);

    /// <summary>
    /// Lease validity without renewal, and therefore the crash failover detection latency. Defaults to 15 seconds;
    /// values outside [<see cref="MinLeaseDuration"/>, <see cref="MaxLeaseDuration"/>] are clamped with a warning.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often the active instance renews its lease. Defaults to 5 seconds; invalid values use the
    /// <see cref="MaxRenewInterval(TimeSpan)"/> maximum for the lease duration with a warning.
    /// </summary>
    public TimeSpan RenewInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// Delay between acquisition attempts while holding. Defaults to 2 seconds; invalid values use
    /// <see cref="DefaultRetryInterval"/> with a warning.
    /// </summary>
    public TimeSpan RetryInterval { get; set; } = DefaultRetryInterval;

    /// <summary>
    /// Maximum time a graceful stop may drain while renewing the lease. On timeout, the lease is left to lapse.
    /// Defaults to 30 seconds; invalid values use <see cref="DefaultStopTimeout"/> with a warning.
    /// </summary>
    public TimeSpan StopTimeout { get; set; } = DefaultStopTimeout;

    /// <summary>
    /// Maximum consecutive transient failures before a subscription stops and the group yields the lease.
    /// Used as the default for grouped <see cref="SubscriptionOptions.MaxConsecutiveFailures"/> during registration;
    /// the subscription's own configuration runs afterward and can override it. Defaults to
    /// <see cref="DefaultMaxConsecutiveFailures"/>; zero or negative means unlimited retries.
    /// </summary>
    public int MaxConsecutiveFailures { get; set; } = DefaultMaxConsecutiveFailures;

    /// <summary>
    /// Delay before rejoining as a holding instance after the circuit breaker opens. Defaults to 4 minutes;
    /// invalid values use <see cref="DefaultCircuitBreakerDelay"/> with a warning.
    /// </summary>
    public TimeSpan CircuitBreakerDelay { get; set; } = DefaultCircuitBreakerDelay;
}
