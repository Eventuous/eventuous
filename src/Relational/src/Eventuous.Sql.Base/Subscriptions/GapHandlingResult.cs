// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Sql.Base.Subscriptions;

/// <summary>
/// The outcome of an attempt to handle a gap in the global position sequence.
/// </summary>
public enum GapHandlingResult {
    /// <summary>
    /// The gap wasn't handled, and it's unknown if an append can still fill it. The gap can be skipped when
    /// <see cref="SqlSubscriptionOptionsBase.GapSkipTimeoutMs"/> expires.
    /// </summary>
    Failed,

    /// <summary>
    /// An append that is still open might fill the gap, so it must not be skipped.
    /// </summary>
    Pending,

    /// <summary>
    /// The position is filled, so the next poll reads it.
    /// </summary>
    Resolved,
}
