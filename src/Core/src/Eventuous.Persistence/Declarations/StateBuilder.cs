// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Declares how a state is loaded. Without any rules, the whole stream is replayed.
/// </summary>
/// <typeparam name="TState">State type</typeparam>
[PublicAPI]
public sealed class StateBuilder<TState> where TState : State<TState>, new() {
    readonly PersistenceCatalogBuilder _catalog;
    readonly HashSet<Type>             _replayFrom;
    readonly ICollection<Type>         _handledEventTypes;

    internal StateBuilder(PersistenceCatalogBuilder catalog, HashSet<Type> replayFrom, ICollection<Type> handledEventTypes) {
        _catalog           = catalog;
        _replayFrom        = replayFrom;
        _handledEventTypes = handledEventTypes;
    }

    /// <summary>
    /// Declares a business event that is enough to build the state without the events before it.
    /// The state is loaded from the newest event of this type. A state can have several such event types.
    /// </summary>
    /// <remarks>
    /// The loaded history starts at that event too, both in <see cref="Aggregate{T}.Original"/> and in <see cref="FoldedEventStream{T}.Events"/>.
    /// Domain logic must use the state to find out about anything that happened before. The store must support reading streams backwards.
    /// Events before the replay point are not converted, but stores can still deserialize some of them, so keep their stored types registered.
    /// </remarks>
    /// <typeparam name="TEvent">Domain event type, the state must handle it</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the state doesn't handle the event, or if the catalog is already created</exception>
    public StateBuilder<TState> ReplayFrom<TEvent>() where TEvent : class {
        _catalog.EnsureNotFrozen();

        if (!_handledEventTypes.Contains(typeof(TEvent))) {
            throw new PersistenceConfigurationException(
                $"{typeof(TState).FullName} cannot be replayed from {typeof(TEvent).FullName}, because it doesn't handle this event. Add On<{typeof(TEvent).Name}>() to the state"
            );
        }

        _replayFrom.Add(typeof(TEvent));

        return this;
    }
}
