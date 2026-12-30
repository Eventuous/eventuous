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
    readonly StateRules                _rules;
    readonly ICollection<Type>         _handledEventTypes;

    internal StateBuilder(PersistenceCatalogBuilder catalog, StateRules rules, ICollection<Type> handledEventTypes) {
        _catalog           = catalog;
        _rules             = rules;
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

        EnsureHandled(typeof(TEvent));

        if (_rules.Snapshot?.EventType == typeof(TEvent)) throw UsedTwice(typeof(TEvent));

        _rules.ReplayFrom.Add(typeof(TEvent));

        return this;
    }

    /// <summary>
    /// Declares an event that is created from the state and stored with the events, so that the next load doesn't need the older ones.
    /// A state can have one snapshot. Finish the declaration with <see cref="SnapshotBuilder{TState}.Every"/> and
    /// <see cref="SnapshotBuilder{TState}.InSameStream"/>.
    /// </summary>
    /// <remarks>
    /// <para>After a load from a snapshot, the older events aren't there. Domain logic must use the state to find out what happened before,
    /// so the snapshot must include everything that the state needs for it.</para>
    /// <para>Snapshots don't replace the history. Without the older events, a snapshot cannot be changed, and other states and projections
    /// of the stream can be wrong.</para>
    /// <para>To change what a snapshot contains or means, map it to a new stored contract, and keep the old one registered. Old snapshots
    /// are then skipped, or converted if the event map has a rule to read them.</para>
    /// <para>A state with an identity must be used by ID, for example, with <c>GetId</c> in a command service. If its stream is addressed
    /// by name, the state has no ID, so the error is logged and no snapshot is stored.</para>
    /// </remarks>
    /// <example>
    /// <code>
    /// services.AddPersistence().Stream&lt;AccountId&gt;("Account", map, stream => stream
    ///     .For&lt;AccountState&gt;(state => state
    ///         .ReplayFrom&lt;PeriodOpened&gt;()
    ///         .Snapshot&lt;BalanceBroughtForward&gt;(s => new(s.Balance))
    ///         .Every(100)
    ///         .OrAfter&lt;DayClosed&gt;()
    ///         .InSameStream()
    ///     )
    /// );
    /// </code>
    /// </example>
    /// <param name="create">Function that creates the snapshot from the final state. If it fails, the error is logged and the events are stored without a snapshot.</param>
    /// <typeparam name="TEvent">Domain type of the snapshot. The state must handle it, and it cannot be used for business events.</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the state doesn't handle the snapshot or already has one, if the type is also used
    /// with <see cref="ReplayFrom{TEvent}"/>, or if the catalog is already created</exception>
    public SnapshotBuilder<TState> Snapshot<TEvent>(Func<TState, TEvent> create) where TEvent : class {
        ArgumentNullException.ThrowIfNull(create);
        _catalog.EnsureNotFrozen();
        EnsureHandled(typeof(TEvent));

        if (_rules.Snapshot is { } other) {
            throw new PersistenceConfigurationException(
                $"{typeof(TState).FullName} cannot have the snapshot {typeof(TEvent).FullName}, because it already has {other.EventType.FullName}"
            );
        }

        if (_rules.ReplayFrom.Contains(typeof(TEvent))) throw UsedTwice(typeof(TEvent));

        _rules.Snapshot = new(typeof(TEvent), state => Create((TState)state));

        return new(_catalog, this, _rules.Snapshot);

        // A snapshot with an empty ID could make the stream impossible to load
        TEvent Create(TState state)
            => state.HasRequiredId
                ? create(state)
                : throw new InvalidOperationException(
                    $"{typeof(TState).FullName} has no ID, because the stream is addressed by name. Load and store the state by ID, or use a state without an identity"
                );
    }

    void EnsureHandled(Type eventType) {
        if (_handledEventTypes.Contains(eventType)) return;

        throw new PersistenceConfigurationException(
            $"{typeof(TState).FullName} cannot be replayed from {eventType.FullName}, because it doesn't handle this event. Add On<{eventType.Name}>() to the state"
        );
    }

    static PersistenceConfigurationException UsedTwice(Type eventType)
        => new(
            $"{typeof(TState).FullName} uses {eventType.FullName} for both {nameof(ReplayFrom)} and {nameof(Snapshot)}. "
          + "A snapshot is generated, so it cannot be a business event too"
        );
}
