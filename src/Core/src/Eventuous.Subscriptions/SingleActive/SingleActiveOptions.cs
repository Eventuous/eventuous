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
    /// The maximum accepted <see cref="RetryInterval"/>. Above it the poll is treated as a
    /// configuration mistake and clamped. The ceiling is deliberately far below what
    /// <see cref="Task.Delay(TimeSpan, CancellationToken)"/> can even accept (~49.7 days), so anything
    /// that survives the clamp is guaranteed to be a supported delay.
    /// </summary>
    public static readonly TimeSpan MaxRetryInterval = TimeSpan.FromHours(1);

    /// <summary>
    /// Default for <see cref="RetryInterval"/>, and the fallback when it is set to an unsupported value.
    /// </summary>
    public static readonly TimeSpan DefaultRetryInterval = TimeSpan.FromSeconds(2);

    /// <summary>
    /// The maximum accepted <see cref="StopTimeout"/>. Above it the value is treated as a configuration
    /// mistake and clamped, mirroring <see cref="MaxRetryInterval"/>.
    /// </summary>
    public static readonly TimeSpan MaxStopTimeout = TimeSpan.FromHours(1);

    /// <summary>Default for <see cref="StopTimeout"/>, and the fallback when it is set to an unsupported value.</summary>
    public static readonly TimeSpan DefaultStopTimeout = TimeSpan.FromSeconds(30);

    /// <summary>Default for <see cref="MaxConsecutiveFailures"/>.</summary>
    public const int DefaultMaxConsecutiveFailures = 5;

    /// <summary>Default for <see cref="CircuitBreakerDelay"/>, and the fallback when it is set to an unsupported value.</summary>
    public static readonly TimeSpan DefaultCircuitBreakerDelay = TimeSpan.FromMinutes(4);

    /// <summary>
    /// The maximum accepted <see cref="CircuitBreakerDelay"/>. Above it the value is treated as a
    /// configuration mistake and clamped, mirroring <see cref="MaxRetryInterval"/>.
    /// </summary>
    public static readonly TimeSpan MaxCircuitBreakerDelay = TimeSpan.FromHours(1);

    /// <summary>
    /// How long a lease stays valid without renewal. On crash, this is the failover detection latency.
    /// Default is 15 seconds; values outside [<see cref="MinLeaseDuration"/>, <see cref="MaxLeaseDuration"/>]
    /// are clamped with a warning.
    /// </summary>
    public TimeSpan LeaseDuration { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>
    /// How often the active instance renews its lease. Default is 5 seconds.
    /// </summary>
    public TimeSpan RenewInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// How often a holding instance retries acquiring the lease. Default is 2 seconds; values that
    /// aren't positive or exceed <see cref="MaxRetryInterval"/> are clamped to
    /// <see cref="DefaultRetryInterval"/> with a warning.
    /// </summary>
    public TimeSpan RetryInterval { get; set; } = DefaultRetryInterval;

    /// <summary>
    /// How long a graceful stop may drain while renewing the lease before the wait is cut short and the
    /// lease is left to lapse, so the fence holds until its natural expiry. Default is 30 seconds; values
    /// that aren't positive or exceed <see cref="MaxStopTimeout"/> are clamped to
    /// <see cref="DefaultStopTimeout"/> with a warning.
    /// </summary>
    public TimeSpan StopTimeout { get; set; } = DefaultStopTimeout;

    /// <summary>
    /// Maximum consecutive transient failures per subscription before it gives up and stops, causing
    /// the group to yield the lease. Propagated to each subscription's
    /// <see cref="SubscriptionOptions.MaxConsecutiveFailures"/> at startup unless the subscription
    /// already has a non-default value. Default is <see cref="DefaultMaxConsecutiveFailures"/>;
    /// set to 0 or negative for unlimited retries.
    /// </summary>
    public int MaxConsecutiveFailures { get; set; } = DefaultMaxConsecutiveFailures;

    /// <summary>
    /// How long to wait after the circuit breaker opens before rejoining the group as a holding instance.
    /// Default is 4 minutes; values that aren't positive or exceed <see cref="MaxCircuitBreakerDelay"/>
    /// are clamped to <see cref="DefaultCircuitBreakerDelay"/> with a warning.
    /// </summary>
    public TimeSpan CircuitBreakerDelay { get; set; } = DefaultCircuitBreakerDelay;
}
