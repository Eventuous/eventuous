// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;

namespace Eventuous;

/// <summary>
/// Declares when snapshots of a state are created, and where they are stored.
/// Both <see cref="Every"/> and <see cref="InSameStream"/> are required.
/// </summary>
/// <typeparam name="TState">State type</typeparam>
[PublicAPI]
public sealed class SnapshotBuilder<TState> where TState : State<TState>, new() {
    readonly PersistenceCatalogBuilder _catalog;
    readonly StateBuilder<TState>      _state;
    readonly SnapshotDeclaration       _snapshot;

    internal SnapshotBuilder(PersistenceCatalogBuilder catalog, StateBuilder<TState> state, SnapshotDeclaration snapshot) {
        _catalog  = catalog;
        _state    = state;
        _snapshot = snapshot;
    }

    /// <summary>
    /// Creates a snapshot when at least this many business events are stored since the last replay point, which is the last snapshot
    /// or the last event declared with <see cref="StateBuilder{TState}.ReplayFrom{TEvent}"/>.
    /// </summary>
    /// <param name="events">Number of events, at least one</param>
    /// <exception cref="PersistenceConfigurationException">Thrown if the catalog is already created</exception>
    public SnapshotBuilder<TState> Every(int events) {
        _catalog.EnsureNotFrozen();

        if (events < 1) {
            _catalog.Issues.Add(
                $"{typeof(TState).FullName} cannot have a snapshot {_snapshot.EventType.FullName} every {events} events, the number must be at least 1"
            );
        }

        _snapshot.Every = events;

        return this;
    }

    /// <summary>
    /// Also creates a snapshot after this business event. It can be used for several event types.
    /// </summary>
    /// <typeparam name="TEvent">Domain event type</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the catalog is already created</exception>
    public SnapshotBuilder<TState> OrAfter<TEvent>() where TEvent : class {
        _catalog.EnsureNotFrozen();

        if (typeof(TEvent) == _snapshot.EventType) {
            _catalog.Issues.Add(
                $"{typeof(TState).FullName} cannot have a snapshot after {typeof(TEvent).FullName}, because this is the snapshot itself"
            );
        }
        else {
            _snapshot.OrAfter.Add(typeof(TEvent));
        }

        return this;
    }

    /// <summary>
    /// Stores snapshots in the stream of the state, in the same append as the events
    /// </summary>
    /// <remarks>
    /// A snapshot is a marked event, so subscriptions get it too, and it counts for the stream version. It's always the last event of the append.
    /// It is only created if the state is known to match the stream: it was loaded by the library, and the append expects the loaded version.
    /// </remarks>
    /// <returns>Builder of the state, to add other rules</returns>
    /// <exception cref="PersistenceConfigurationException">Thrown if the catalog is already created</exception>
    public StateBuilder<TState> InSameStream() {
        _catalog.EnsureNotFrozen();
        _snapshot.HasPlacement = true;

        return _state;
    }
}

/// <summary>
/// Rules of a state, which can be added until the catalog is created
/// </summary>
sealed class StateRules {
    public HashSet<Type>        ReplayFrom { get; } = [];
    public SnapshotDeclaration? Snapshot   { get; set; }

    // A state can have only one, but the others are still checked
    public List<SnapshotDeclaration> RejectedSnapshots { get; } = [];

    public IEnumerable<SnapshotDeclaration> AllSnapshots => Snapshot == null ? [] : RejectedSnapshots.Prepend(Snapshot);
}

sealed class SnapshotDeclaration(Type eventType, Func<object, object?> create) {
    public Type          EventType    { get; } = eventType;
    public HashSet<Type> OrAfter      { get; } = [];
    public int?          Every        { get; set; }
    public bool          HasPlacement { get; set; }

    public void Check(Type stateType, PersistenceIssues issues) {
        if (Every == null) AddIncomplete("Every(n)");
        if (!HasPlacement) AddIncomplete("InSameStream()");

        return;

        void AddIncomplete(string missing) => issues.Add($"The snapshot {EventType.FullName} of {stateType.FullName} is incomplete, add {missing}");
    }

    // Without a number, the declaration is rejected
    public SnapshotRule Build() => new(EventType, Every ?? 1, OrAfter.ToFrozenSet(), create);
}
