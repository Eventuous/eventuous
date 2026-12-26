// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Persistence;

static class StoreOutcomes {
    /// <summary>
    /// Tells if the exception from loading or storing events is an outcome that callers of a command service act on,
    /// so it's returned as an error result. Any other exception is a failure that must propagate.
    /// </summary>
    public static bool IsExpectedStoreOutcome(this Exception exception)
        => exception is OptimisticConcurrencyException or StreamNotFound or AggregateNotFoundException;
}
