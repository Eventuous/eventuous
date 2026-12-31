// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;

namespace Eventuous;

/// <summary>
/// Immutable set of persistence declarations of an application, with one entry per logical store.
/// </summary>
[PublicAPI]
public sealed class PersistenceCatalog {
    readonly StoreEntry?                          _defaultEntry;
    readonly FrozenDictionary<string, StoreEntry> _keyedEntries;
    readonly FrozenSet<Type>                      _states;
    readonly FrozenSet<Type>                      _streamStates;
    readonly FrozenSet<Type>                      _ids;
    readonly StreamDescription[]                  _streams;

    internal PersistenceCatalog(IReadOnlyCollection<StoreEntry> entries) {
        _defaultEntry = entries.FirstOrDefault(x => x.Key == null);
        _keyedEntries = entries.Where(x => x.Key != null).ToFrozenDictionary(x => x.Key!);
        _states       = entries.SelectMany(x => x.Profiles).Select(x => x.StateType).ToFrozenSet();
        _streamStates = entries.SelectMany(x => x.Profiles).Where(x => x.IdType != null).Select(x => x.StateType).ToFrozenSet();
        _streams      = [.. entries.SelectMany(x => x.Streams)];
        _ids          = _streams.Select(x => x.IdType).ToFrozenSet();
    }

    /// <summary>
    /// Creates a catalog from declarations and registers the stored event types of their event maps.
    /// </summary>
    /// <param name="configure">Function that declares streams and states per store</param>
    /// <param name="typeMapper">Type mapper used by the event serializer, the default is <see cref="TypeMap.Instance"/></param>
    /// <returns>New catalog</returns>
    /// <exception cref="PersistenceConfigurationException">Thrown if declarations are invalid or conflict with each other,
    /// if stored types cannot be registered, or if a declared state handles an unknown event. It has all the issues, not just the first one.</exception>
    public static PersistenceCatalog Create(Action<PersistenceCatalogBuilder> configure, ITypeMapper? typeMapper = null) {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new PersistenceCatalogBuilder();
        configure(builder);

        var issues  = new PersistenceIssues();
        var catalog = builder.Build([], typeMapper ?? TypeMap.Instance, issues);
        issues.ThrowIfAny();

        return catalog;
    }

    /// <summary>
    /// Gets the entry of a logical store, or null if the store is not declared. The default store has no key.
    /// </summary>
    internal StoreEntry? GetEntry(string? key) => key == null ? _defaultEntry : _keyedEntries.GetValueOrDefault(key);

    /// <summary>
    /// Checks if any store has a profile for the state.
    /// </summary>
    internal bool CoversState(Type stateType) => _states.Contains(stateType);

    /// <summary>
    /// Checks if any store declares the state in a stream.
    /// </summary>
    internal bool HasStream(Type stateType) => _streamStates.Contains(stateType);

    /// <summary>
    /// Checks if any store has a stream declaration for the ID type.
    /// </summary>
    internal bool CoversId(Type idType) => _ids.Contains(idType);

    /// <summary>
    /// Throws if the legacy map has a rule for an ID type that has a stream declaration in any store.
    /// </summary>
    internal void RejectLegacyMap(StreamNameMap map) {
        var issues = new PersistenceIssues();
        FindLegacyConflicts(map, issues);
        issues.ThrowIfAny();
    }

    /// <summary>
    /// Finds ID types that have both a rule in the legacy map and a stream declaration in any store.
    /// </summary>
    internal void FindLegacyConflicts(StreamNameMap map, PersistenceIssues issues) {
        foreach (var stream in _streams.Where(x => x.HasMapping(map))) issues.Add(LegacyMapConflict(stream.IdType).Message);
    }

    /// <summary>
    /// Throws if a command service already uses another catalog.
    /// </summary>
    internal void RejectOtherCatalog(PersistenceCatalog? current, Type serviceType) {
        if (current != null && !ReferenceEquals(current, this)) {
            throw new PersistenceConfigurationException(
                $"{serviceType.FullName} already uses another persistence catalog. Bind all the stores and services to the same catalog"
            );
        }
    }

    internal static PersistenceConfigurationException LegacyMapConflict(Type idType)
        => new($"{idType.FullName} has both a stream declaration and a rule in {nameof(StreamNameMap)}, remove one of them");
}

/// <summary>
/// Declarations of one logical store.
/// </summary>
sealed class StoreEntry(string? key, IEnumerable<StreamDescription> streams, IEnumerable<StateProfile> profiles) {
    readonly FrozenDictionary<Type, StreamDescription> _streams  = streams.ToFrozenDictionary(x => x.IdType);
    readonly FrozenDictionary<Type, StateProfile>      _profiles = profiles.ToFrozenDictionary(x => x.StateType);

    /// <summary>
    /// Store key, null for the default store.
    /// </summary>
    public string? Key { get; } = key;

    /// <summary>
    /// Store name for messages.
    /// </summary>
    public string DisplayName => GetDisplayName(Key);

    public static string GetDisplayName(string? key) => key == null ? "the default store" : $"store '{key}'";

    public IEnumerable<StreamDescription> Streams => _streams.Values;

    public IEnumerable<StateProfile> Profiles => _profiles.Values;

    public StreamDescription? GetStream(Type idType) => _streams.GetValueOrDefault(idType);

    public StateProfile? GetProfile(Type stateType) => _profiles.GetValueOrDefault(stateType);
}

/// <summary>
/// Persistence rules of a state in one store. The ID type is null when the state is declared without a stream.
/// Without any types to replay from, the state is loaded by replaying the whole stream.
/// </summary>
/// <param name="StateType">State type</param>
/// <param name="IdType">ID type of the stream</param>
/// <param name="ReplayFrom">Business events that are enough to build the state</param>
/// <param name="Snapshot">Rule to create snapshots, if the state has one</param>
/// <param name="ReservedTypes">Domain types and stored contracts of all the snapshots in the store, business events cannot use them</param>
/// <param name="Events">Event map</param>
sealed record StateProfile(
        Type            StateType,
        Type?           IdType,
        FrozenSet<Type> ReplayFrom,
        SnapshotRule?   Snapshot,
        FrozenSet<Type> ReservedTypes,
        EventMap        Events
    ) {
    public bool HasReplayPoints => ReplayFrom.Count > 0 || Snapshot != null;
}
