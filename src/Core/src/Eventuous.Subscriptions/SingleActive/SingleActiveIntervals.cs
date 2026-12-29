// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Microsoft.Extensions.Logging;

using static Eventuous.Subscriptions.SingleActive.SingleActiveOptions;

namespace Eventuous.Subscriptions.SingleActive;

// The validated intervals one single-active run uses: clamped once in From, then reused for every
// acquire, renew, and retry delay.
internal readonly record struct SingleActiveIntervals(TimeSpan LeaseDuration, TimeSpan RenewInterval, TimeSpan RetryInterval, TimeSpan StopTimeout, int MaxConsecutiveFailures, TimeSpan CircuitBreakerDelay) {
    // Clamps the lease duration into the supported range, the renew interval to a third of it (and
    // positive), and the retry interval to a positive, supported delay, warning on each clamp.
    // Validated once per run; internal for direct unit testing of the clamping.
    internal static SingleActiveIntervals From(SingleActiveOptions options, ILogger? log, string groupName) {
        var leaseDuration = options.LeaseDuration;

        if (leaseDuration < MinLeaseDuration || leaseDuration > MaxLeaseDuration) {
            var clamped = TimeSpan.FromSeconds(Math.Clamp(leaseDuration.TotalSeconds, MinLeaseDuration.TotalSeconds, MaxLeaseDuration.TotalSeconds));

            log?.LogWarning(
                "Lease duration {Configured} for group {Group} is outside the supported range [{Minimum}, {Maximum}]; clamping to {Clamped}",
                leaseDuration, groupName, MinLeaseDuration, MaxLeaseDuration, clamped
            );
            leaseDuration = clamped;
        }

        var renewInterval    = options.RenewInterval;
        var maxRenewInterval = MaxRenewInterval(leaseDuration);

        if (renewInterval <= TimeSpan.Zero || renewInterval > maxRenewInterval) {
            log?.LogWarning(
                "Renew interval {Configured} for group {Group} must be positive and at most a third of the lease duration; clamping to {Clamped}",
                renewInterval, groupName, maxRenewInterval
            );
            renewInterval = maxRenewInterval;
        }

        var retryInterval = options.RetryInterval;

        if (retryInterval <= TimeSpan.Zero || retryInterval > MaxRetryInterval) {
            log?.LogWarning(
                "Retry interval {Configured} for group {Group} must be positive and at most {Maximum}; clamping to {Default}",
                retryInterval, groupName, MaxRetryInterval, DefaultRetryInterval
            );
            retryInterval = DefaultRetryInterval;
        }

        var stopTimeout = options.StopTimeout;

        if (stopTimeout <= TimeSpan.Zero || stopTimeout > MaxStopTimeout) {
            log?.LogWarning(
                "Stop timeout {Configured} for group {Group} must be positive and at most {Maximum}; clamping to {Default}",
                stopTimeout, groupName, MaxStopTimeout, DefaultStopTimeout
            );
            stopTimeout = DefaultStopTimeout;
        }

        var circuitBreakerDelay = options.CircuitBreakerDelay;

        if (circuitBreakerDelay <= TimeSpan.Zero || circuitBreakerDelay > MaxCircuitBreakerDelay) {
            log?.LogWarning(
                "Circuit breaker delay {Configured} for group {Group} must be positive and at most {Maximum}; clamping to {Default}",
                circuitBreakerDelay, groupName, MaxCircuitBreakerDelay, DefaultCircuitBreakerDelay
            );
            circuitBreakerDelay = DefaultCircuitBreakerDelay;
        }

        return new(leaseDuration, renewInterval, retryInterval, stopTimeout, options.MaxConsecutiveFailures, circuitBreakerDelay);
    }
}
