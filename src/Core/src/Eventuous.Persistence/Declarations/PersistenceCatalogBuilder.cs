// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;

namespace Eventuous;

/// <summary>
/// Collects the declarations of a <see cref="PersistenceCatalog"/>. It cannot be used after the catalog is created.
/// </summary>
[PublicAPI]
public sealed class PersistenceCatalogBuilder {
    readonly List<LogicalStoreBuilder> _stores = [];

    bool _frozen;

    internal PersistenceCatalogBuilder() { }

    /// <summary>
    /// Selects a logical store to declare its streams and states. Selecting the same store again adds to its declarations.
    /// </summary>
    /// <param name="key">Store key, omit it for the default store</param>
    /// <exception cref="PersistenceConfigurationException">Thrown if the key is blank, or if the catalog is already created</exception>
    public LogicalStoreBuilder Store(string? key = null) {
        EnsureNotFrozen();

        if (key != null && string.IsNullOrWhiteSpace(key)) {
            throw new PersistenceConfigurationException("Store key cannot be blank");
        }

        var store = _stores.Find(x => x.Key == key);

        if (store == null) {
            store = new(this, key);
            _stores.Add(store);
        }

        return store;
    }

    /// <summary>
    /// Creates a catalog, and freezes the declarations. It can be called again for other store keys.
    /// </summary>
    /// <param name="storeKeys">Keys of all the known stores. Those without declarations get empty entries, so using them for a declared state
    /// fails with a clear reason.</param>
    /// <param name="typeMapper">Type mapper used by the event serializer</param>
    internal PersistenceCatalog Build(IEnumerable<string?> storeKeys, ITypeMapper typeMapper) {
        _frozen = true;

        // A state can handle events registered by the map of another store, so all the maps go first
        foreach (var store in _stores) store.RegisterTypes(typeMapper, true);
        foreach (var store in _stores) store.RegisterTypes(typeMapper, false);

        var undeclared = storeKeys.Except(_stores.Select(x => x.Key)).Select(x => new StoreEntry(x, [], []));

        return new([.. _stores.Select(x => x.Build(typeMapper)), .. undeclared]);
    }

    /// <summary>
    /// Throws if the event serializer uses another type mapper, which has other names for the stored types.
    /// Types that it doesn't know at all are not checked, because the serializer rejects them.
    /// </summary>
    internal void RejectOtherNames(ITypeMapper typeMapper, ITypeMapper serializerMapper) {
        if (ReferenceEquals(typeMapper, serializerMapper)) return;

        foreach (var type in _stores.SelectMany(x => x.StoredTypes)) {
            if (!typeMapper.TryGetTypeName(type, out var name)) continue;

            var hasOtherName = serializerMapper.TryGetTypeName(type, out var otherName) && otherName != name;
            var hasOtherType = serializerMapper.TryGetType(name, out var otherType) && otherType != type;

            if (!hasOtherName && !hasOtherType) continue;

            throw new PersistenceConfigurationException(
                $"{type.FullName} is stored as {name}, but the event serializer uses another type mapper, where "
              + (hasOtherName ? $"its name is {otherName}" : $"this name belongs to {otherType!.FullName}")
              + ". Use the same type mapper for the event serializer and the persistence declarations"
            );
        }
    }

    internal void EnsureNotFrozen() {
        if (_frozen) throw new PersistenceConfigurationException("Persistence declarations cannot change after the catalog is created");
    }
}

/// <summary>
/// Declares the streams and states of one logical store.
/// </summary>
[PublicAPI]
public sealed class LogicalStoreBuilder {
    readonly PersistenceCatalogBuilder           _catalog;
    readonly Dictionary<Type, StreamDescription> _streams = new();
    readonly Dictionary<Type, DeclaredState>     _states  = new();
    readonly HashSet<EventMap>                   _maps    = [];

    internal LogicalStoreBuilder(PersistenceCatalogBuilder catalog, string? key) {
        _catalog = catalog;
        Key      = key;
    }

    internal string? Key { get; }

    /// <summary>
    /// Declares streams named <c>{prefix}-{id}</c> for an ID type, and the states loaded from them.
    /// </summary>
    /// <param name="prefix">Stream name prefix, it cannot be blank or contain a hyphen</param>
    /// <param name="events">Event map for all the states of the stream</param>
    /// <param name="configure">Function that declares the states</param>
    /// <typeparam name="TId">ID type</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the prefix is invalid, if the declaration conflicts with another one
    /// in the same store, or if the catalog is already created</exception>
    public LogicalStoreBuilder Stream<TId>(string prefix, EventMap events, Action<StreamBuilder<TId>> configure) where TId : Id {
        // The category and the ID are split at the first hyphen
        if (string.IsNullOrWhiteSpace(prefix) || prefix.Contains('-')) {
            throw new PersistenceConfigurationException(
                $"Stream prefix '{prefix}' for {typeof(TId).FullName} is invalid, it cannot be blank or contain a hyphen"
            );
        }

        return Stream(id => new($"{prefix}-{id.Value}"), events, configure);
    }

    /// <summary>
    /// Declares streams with custom names for an ID type, and the states loaded from them.
    /// </summary>
    /// <param name="getName">Deterministic function that gets the stream name for an ID</param>
    /// <param name="events">Event map for all the states of the stream</param>
    /// <param name="configure">Function that declares the states</param>
    /// <typeparam name="TId">ID type</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the declaration conflicts with another one in the same store,
    /// or if the catalog is already created</exception>
    public LogicalStoreBuilder Stream<TId>(Func<TId, StreamName> getName, EventMap events, Action<StreamBuilder<TId>> configure) where TId : Id {
        ArgumentNullException.ThrowIfNull(getName);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(configure);
        _catalog.EnsureNotFrozen();

        if (!_streams.TryAdd(typeof(TId), new StreamDescription<TId>(getName))) {
            throw new PersistenceConfigurationException($"{typeof(TId).FullName} already has a stream declaration in {DisplayName}");
        }

        _maps.Add(events);
        configure(new(this, events));

        return this;
    }

    /// <summary>
    /// Declares the event map of a state that keeps its existing stream names.
    /// </summary>
    /// <param name="events">Event map</param>
    /// <typeparam name="TState">State type</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the state is already declared in the same store,
    /// or if the catalog is already created</exception>
    public LogicalStoreBuilder State<TState>(EventMap events) where TState : State<TState>, new() => State<TState>(events, _ => { });

    /// <summary>
    /// Declares the event map of a state that keeps its existing stream names, and how the state is loaded.
    /// </summary>
    /// <param name="events">Event map</param>
    /// <param name="configure">Function that declares the rules of the state</param>
    /// <typeparam name="TState">State type</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the state is already declared in the same store, if a rule is invalid,
    /// or if the catalog is already created</exception>
    public LogicalStoreBuilder State<TState>(EventMap events, Action<StateBuilder<TState>> configure) where TState : State<TState>, new() {
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(configure);

        var state = AddState<TState>(null, events);
        _maps.Add(events);
        configure(state);

        return this;
    }

    internal StateBuilder<TState> AddState<TState>(Type? idType, EventMap events) where TState : State<TState>, new() {
        _catalog.EnsureNotFrozen();

        var stateType = typeof(TState);

        if (idType != null && GetStateIdType(stateType) is { } stateIdType && stateIdType != idType) {
            throw new PersistenceConfigurationException(
                $"{stateType.FullName} is identified by {stateIdType.FullName}, it cannot be declared in the stream of {idType.FullName}"
            );
        }

        var state = new DeclaredState(new(stateType, idType, [], null, [], events), new(), new TState().GetRegisteredEventTypes());

        if (!_states.TryAdd(stateType, state)) {
            throw new PersistenceConfigurationException($"{stateType.FullName} is already declared in {DisplayName}");
        }

        return new(_catalog, state.Rules, state.HandledEventTypes);
    }

    /// <summary>
    /// Stored contracts of the event maps, and the events that the states handle as they are stored.
    /// </summary>
    internal IEnumerable<Type> StoredTypes
        => _maps.SelectMany(x => x.StoredTypes)
            .Concat(_states.Values.SelectMany(x => x.HandledEventTypes.Where(e => !IsMapped(x.Profile.Events, e))))
            .Distinct();

    internal void RegisterTypes(ITypeMapper typeMapper, bool named) {
        foreach (var map in _maps) {
            try {
                map.RegisterTypes(typeMapper, named);
            } catch (ArgumentException e) {
                throw new PersistenceConfigurationException($"Cannot register the stored event types of {DisplayName}: {e.Message}", e);
            }
        }
    }

    internal StoreEntry Build(ITypeMapper typeMapper) {
        foreach (var (profile, _, handledEventTypes) in _states.Values) {
            foreach (var eventType in handledEventTypes) EnsureCanHandle(profile, eventType, typeMapper);
        }

        StateProfile[] profiles = [
            .. _states.Values.Select(x => x.Profile with {
                    ReplayFrom = x.Rules.ReplayFrom.ToFrozenSet(),
                    Snapshot = x.Rules.Snapshot?.Build(x.Profile.StateType),
                }
            ),
        ];

        var reservedTypes = GetReservedTypes(profiles, typeMapper);

        return new(Key, _streams.Values, profiles.Select(x => x with { ReservedTypes = reservedTypes }));
    }

    /// <summary>
    /// Gets the domain types and the stored contracts of all the snapshots, and checks that nothing else in the store uses them
    /// </summary>
    FrozenSet<Type> GetReservedTypes(StateProfile[] profiles, ITypeMapper typeMapper) {
        var owners = new Dictionary<Type, Type>();

        foreach (var profile in profiles) {
            if (profile.Snapshot is not { } snapshot) continue;

            EnsureCanWrite(profile, snapshot.EventType, typeMapper);
            foreach (var eventType in snapshot.OrAfter) EnsureCanWrite(profile, eventType, typeMapper);

            var storedType = profile.Events.GetStoredType(snapshot.EventType) ?? snapshot.EventType;

            foreach (var type in new[] { snapshot.EventType, storedType }.Distinct()) {
                if (owners.TryAdd(type, profile.StateType)) continue;

                throw new PersistenceConfigurationException(
                    $"{profile.StateType.FullName} and {owners[type].FullName} use {type.FullName} for a snapshot in {DisplayName}. "
                  + "Each state needs its own snapshot type and stored contract"
                );
            }

            foreach (var map in _maps) {
                if (map.GetDomainType(storedType) is not { } domainType || domainType == snapshot.EventType) continue;

                throw new PersistenceConfigurationException(
                    $"{storedType.FullName} is the stored contract of the snapshot {snapshot.EventType.FullName} of {profile.StateType.FullName}, "
                  + $"but another event map in {DisplayName} reads it as {domainType.FullName}"
                );
            }

            foreach (var map in _maps) {
                // Reading old business events stored as this type is fine, but new ones would be rejected
                if (map.GetDomainType(snapshot.EventType) is not { } domainType
                 || domainType == snapshot.EventType
                 || map.GetStoredType(domainType) != snapshot.EventType) continue;

                throw new PersistenceConfigurationException(
                    $"{snapshot.EventType.FullName} is the snapshot of {profile.StateType.FullName}, "
                  + $"but another event map in {DisplayName} stores {domainType.FullName} as this type"
                );
            }
        }

        foreach (var profile in profiles) {
            if (profile.Snapshot?.OrAfter.FirstOrDefault(owners.ContainsKey) is not { } eventType) continue;

            throw new PersistenceConfigurationException(
                $"{profile.StateType.FullName} cannot have a snapshot after {eventType.FullName}, "
              + $"because this type is used for a snapshot of {owners[eventType].FullName} in {DisplayName}"
            );
        }

        // It covers replay points as well, since a state must handle them
        foreach (var state in _states.Values) {
            foreach (var eventType in state.HandledEventTypes) {
                if (!owners.TryGetValue(eventType, out var owner) || owner == state.Profile.StateType) continue;

                throw new PersistenceConfigurationException(
                    $"{state.Profile.StateType.FullName} handles {eventType.FullName}, which is used for a snapshot of {owner.FullName} in {DisplayName}. "
                  + "Only the state itself can use its snapshots"
                );
            }
        }

        return owners.Keys.ToFrozenSet();
    }

    static void EnsureCanWrite(StateProfile profile, Type eventType, ITypeMapper typeMapper) {
        var events = profile.Events;

        if (events.CanWrite(eventType)) return;

        // Without any rule in the map, events are stored as they are
        if (!events.Produces(eventType) && events.GetDomainType(eventType) == null && typeMapper.TryGetTypeName(eventType, out _)) return;

        throw new PersistenceConfigurationException(
            $"{profile.StateType.FullName} uses {eventType.FullName} in the rules of its snapshot, but this event cannot be stored. "
          + "Add it to the event map with Map, or register it in the type mapper"
        );
    }

    static void EnsureCanHandle(StateProfile profile, Type eventType, ITypeMapper typeMapper) {
        var events = profile.Events;

        if (IsMapped(events, eventType)) return;

        // The contract is registered, but the state never gets it because it's converted on read
        if (events.GetDomainType(eventType) is { } domainType) {
            throw new PersistenceConfigurationException(
                $"{profile.StateType.FullName} handles {eventType.FullName}, which its event map reads as {domainType.FullName}, handle that type instead"
            );
        }

        if (!typeMapper.TryGetTypeName(eventType, out _)) {
            throw new PersistenceConfigurationException(
                $"{profile.StateType.FullName} handles {eventType.FullName}, which is neither in its event map nor registered in the type mapper"
            );
        }
    }

    static bool IsMapped(EventMap events, Type eventType) => events.CanWrite(eventType) || events.Produces(eventType);

    string DisplayName => StoreEntry.GetDisplayName(Key);

    static Type? GetStateIdType(Type stateType) {
        for (var type = stateType.BaseType; type != null; type = type.BaseType) {
            if (type.IsGenericType && type.GetGenericTypeDefinition() == typeof(State<,>)) return type.GetGenericArguments()[1];
        }

        return null;
    }

    // The rules can be added until the catalog is created, so the profile gets them only then
    readonly record struct DeclaredState(StateProfile Profile, StateRules Rules, ICollection<Type> HandledEventTypes);
}

/// <summary>
/// Declares the states loaded from the streams of one ID type.
/// </summary>
/// <typeparam name="TId">ID type</typeparam>
[PublicAPI]
public sealed class StreamBuilder<TId> where TId : Id {
    readonly LogicalStoreBuilder _store;
    readonly EventMap            _events;

    internal StreamBuilder(LogicalStoreBuilder store, EventMap events) {
        _store  = store;
        _events = events;
    }

    /// <summary>
    /// Declares a state loaded by replaying the stream.
    /// </summary>
    /// <typeparam name="TState">State type</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the state has another ID type, if it is already declared
    /// in the same store, or if the catalog is already created</exception>
    public StreamBuilder<TId> For<TState>() where TState : State<TState>, new() => For<TState>(_ => { });

    /// <summary>
    /// Declares a state and how it's loaded from the stream.
    /// </summary>
    /// <param name="configure">Function that declares the rules of the state</param>
    /// <typeparam name="TState">State type</typeparam>
    /// <exception cref="PersistenceConfigurationException">Thrown if the state has another ID type, if it is already declared
    /// in the same store, if a rule is invalid, or if the catalog is already created</exception>
    public StreamBuilder<TId> For<TState>(Action<StateBuilder<TState>> configure) where TState : State<TState>, new() {
        ArgumentNullException.ThrowIfNull(configure);

        configure(_store.AddState<TState>(typeof(TId), _events));

        return this;
    }
}
