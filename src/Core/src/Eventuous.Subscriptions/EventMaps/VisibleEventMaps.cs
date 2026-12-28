// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions;

/// <summary>
/// Event maps of the subscription whose handlers are being created on this thread. Handlers register event types in
/// their constructors, where they don't know the subscription yet. Only used to decide about warnings.
/// </summary>
static class VisibleEventMaps {
    [ThreadStatic]
    static EventMapSet? _current;

    public static EventMapSet? Current => _current;

    /// <summary>
    /// Makes the maps visible until the scope is disposed. Null hides the maps of an outer subscription, as creating
    /// a handler can create another subscription.
    /// </summary>
    public static Scope Use(EventMapSet? maps) {
        var scope = new Scope(_current);
        _current = maps;

        return scope;
    }

    public readonly ref struct Scope(EventMapSet? previous) {
        public void Dispose() => _current = previous;
    }
}
