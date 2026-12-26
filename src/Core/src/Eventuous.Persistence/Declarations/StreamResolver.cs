// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Stream to use for an operation. The profile is null when the state has no declarations.
/// </summary>
readonly record struct PersistenceTarget(StreamName Stream, StateProfile? Profile);

/// <summary>
/// The only place that selects the stream name and the state profile. It throws <see cref="PersistenceConfigurationException"/>
/// when declarations cannot be applied, so callers must use it before any I/O.
/// The catalog argument of its methods is the one a command service captured earlier, or null. The catalog of a bound endpoint
/// is always used, and different catalogs are always rejected.
/// </summary>
static class StreamResolver {
    /// <summary>
    /// Gets the effective catalog: the one captured earlier or the one of the endpoints.
    /// Returns null when there is none, and throws when they carry different catalogs, or when an unbound endpoint wraps a bound one.
    /// The other methods do this themselves, so calling it before them is not required.
    /// </summary>
    public static PersistenceCatalog? GetCatalog(PersistenceCatalog? current, IEventReader? reader, IEventWriter? writer)
        => GetCatalog(current, reader, writer, null);

    /// <summary>
    /// Uses the physical stream name as is, with the profile from the effective catalog.
    /// </summary>
    public static PersistenceTarget ForStream<TState>(PersistenceCatalog? catalog, IEventReader? reader, IEventWriter? writer, StreamName stream) {
        var effective = GetCatalog(catalog, reader, writer, typeof(TState));

        if (effective == null || !effective.CoversState(typeof(TState))) return new(stream, null);

        var entry = GetEntry(reader, writer, typeof(TState));

        return WithProfile(entry, GetProfile(entry, typeof(TState)), stream);
    }

    /// <summary>
    /// Uses the naming rule from the effective catalog, or the legacy name if the ID type has no stream declaration.
    /// The legacy name is evaluated only when it is used.
    /// The declaration is found by the static type <typeparamref name="TId"/>, the runtime type of the ID is not considered.
    /// </summary>
    public static PersistenceTarget ForId<TState, TId>(
            PersistenceCatalog? catalog,
            IEventReader?       reader,
            IEventWriter?       writer,
            TId                 id,
            StreamNameMap?      map,
            Func<StreamName>    legacyName
        ) where TId : Id
        => Resolve<TState, TId>(catalog, reader, writer, id, map, legacyName);

    /// <summary>
    /// Uses the naming rule from the effective catalog and throws if there is none.
    /// </summary>
    public static PersistenceTarget ForDeclaredId<TState, TId>(PersistenceCatalog? catalog, IEventReader? reader, IEventWriter? writer, TId id)
        where TId : Id
        => Resolve<TState, TId>(catalog, reader, writer, id, null, null);

    /// <summary>
    /// Commands need both endpoints, so a missing one must be found before the other one is used.
    /// Without a profile, it fails when it is used, as always.
    /// </summary>
    public static PersistenceTarget RequireEndpoints(this PersistenceTarget target, IEventReader? reader, IEventWriter? writer) {
        if (target.Profile == null || (reader != null && writer != null)) return target;

        throw new PersistenceConfigurationException(
            $"The command handler resolved no event {(reader == null ? "reader" : "writer")} for {target.Profile.StateType.FullName}, which has persistence declarations"
        );
    }

    static PersistenceTarget Resolve<TState, TId>(
            PersistenceCatalog? catalog,
            IEventReader?       reader,
            IEventWriter?       writer,
            TId                 id,
            StreamNameMap?      map,
            Func<StreamName>?   legacyName
        ) where TId : Id {
        var stateType = typeof(TState);
        var idType    = typeof(TId);
        var effective = GetCatalog(catalog, reader, writer, stateType);

        if (effective == null) {
            return legacyName != null
                ? new(legacyName(), null)
                : throw new PersistenceConfigurationException(
                    $"Cannot get the stream of {stateType.FullName} by {idType.FullName}, there is no persistence catalog. "
                  + $"Declare the stream and bind the store using {nameof(PersistenceBindingExtensions.WithPersistence)}"
                );
        }

        var coversState = effective.CoversState(stateType);
        var coversId    = effective.CoversId(idType);

        if (!coversState && !coversId) return legacyName != null ? new(legacyName(), null) : throw NoStream(stateType, idType, "the persistence catalog");

        var entry = GetEntry(reader, writer, coversState ? stateType : idType);

        if (coversId) {
            if (map?.HasMapping<TId>() == true) throw PersistenceCatalog.LegacyMapConflict(idType);

            return ResolveDeclared<TId>(entry, stateType, id);
        }

        var profile = GetProfile(entry, stateType);

        if (profile.IdType != null) {
            throw new PersistenceConfigurationException(
                $"{stateType.FullName} is declared in the stream of {profile.IdType.FullName} in {entry.DisplayName}, "
              + $"it cannot be used with {idType.FullName}. Use the declared ID type or a stream name"
            );
        }

        // Legacy names are only for states that have no stream declaration in any store
        if (effective.HasStream(stateType)) {
            throw new PersistenceConfigurationException(
                $"{stateType.FullName} is declared in a stream in another store, but {idType.FullName} has no stream declaration in {entry.DisplayName}. "
              + $"Declare the state there using Stream<{idType.Name}>, or use a stream name"
            );
        }

        return legacyName != null ? WithProfile(entry, profile, legacyName(), id) : throw NoStream(stateType, idType, entry.DisplayName);
    }

    static PersistenceTarget ResolveDeclared<TId>(StoreEntry entry, Type stateType, TId id) where TId : Id {
        if (entry.GetStream(typeof(TId)) is not StreamDescription<TId> stream) throw NoStream(stateType, typeof(TId), entry.DisplayName);

        var profile = entry.GetProfile(stateType);

        if (profile?.IdType != typeof(TId)) {
            throw new PersistenceConfigurationException(
                $"{stateType.FullName} is not declared in the stream of {typeof(TId).FullName} in {entry.DisplayName}. "
              + $"Add For<{stateType.Name}>() to the stream declaration, or use a stream name if the state has its own stream"
            );
        }

        StreamName name;

        try {
            name = stream.GetName(id);
        } catch (InvalidStreamName e) {
            throw InvalidName(entry, profile, id, e);
        }

        return WithProfile(entry, profile, name, id);
    }

    /// <summary>
    /// Creates every target that has a profile. The default stream name value has no name, so it cannot be used.
    /// </summary>
    static PersistenceTarget WithProfile(StoreEntry entry, StateProfile profile, StreamName name, Id? id = null)
        => name != default ? new(name, profile) : throw InvalidName(entry, profile, id);

    static PersistenceConfigurationException InvalidName(StoreEntry entry, StateProfile profile, Id? id, InvalidStreamName? innerException = null) {
        var source = id == null ? "" : $" by {id.GetType().FullName} '{id.Value}'";

        return new($"Stream name for {profile.StateType.FullName}{source} in {entry.DisplayName} is empty, fix the function that returns it", innerException);
    }

    /// <summary>
    /// Gets the entry shared by all the supplied endpoints. The covered type is the reason why they must be bound.
    /// Bound endpoints have the effective catalog at this point.
    /// </summary>
    static StoreEntry GetEntry(IEventReader? reader, IEventWriter? writer, Type coveredType) {
        var readerEntry = GetBoundEntry(reader, "reader");
        var writerEntry = GetBoundEntry(writer, "writer");

        // Undeclared default entries are created per binding, so the key identifies the store
        if (readerEntry != null && writerEntry != null && readerEntry.Key != writerEntry.Key) {
            throw new PersistenceConfigurationException(
                $"Event reader is bound to {readerEntry.DisplayName} and event writer is bound to {writerEntry.DisplayName}, "
              + $"{coveredType.FullName} requires both to be bound to the same store"
            );
        }

        return readerEntry
         ?? writerEntry
         ?? throw new PersistenceConfigurationException($"No event reader or writer is supplied for {coveredType.FullName}, which has persistence declarations");

        StoreEntry? GetBoundEntry(object? endpoint, string role) {
            return endpoint switch {
                null                    => null,
                IPersistenceBound bound => bound.Entry,
                _ => throw new PersistenceConfigurationException(
                    $"Event {role} {endpoint.GetType().Name} is not bound to the persistence catalog, which has declarations for {coveredType.FullName}. "
                  + $"Bind it using {nameof(PersistenceBindingExtensions.WithPersistence)}"
                )
            };
        }
    }

    static PersistenceCatalog? GetCatalog(PersistenceCatalog? current, IEventReader? reader, IEventWriter? writer, Type? stateType) {
        return Select(Select(current, reader, "reader"), writer, "writer");

        PersistenceCatalog? Select(PersistenceCatalog? catalog, object? endpoint, string role) {
            if (endpoint is not IPersistenceBound bound) {
                // The wrapper would hide the declarations, and the operation would use legacy names and unconverted events
                if (PersistenceBindingExtensions.FindBindings(endpoint).FirstOrDefault() is { } inner) {
                    throw new PersistenceConfigurationException(
                        $"Event {role} {endpoint!.GetType().Name} is not bound to a persistence catalog, but it wraps an endpoint bound to {inner.Entry.DisplayName}. "
                      + $"Bind the outermost wrapper using {nameof(PersistenceBindingExtensions.WithPersistence)}"
                    );
                }

                return catalog;
            }

            if (catalog == null || ReferenceEquals(catalog, bound.Catalog)) return bound.Catalog;

            var reason = stateType == null ? "" : $" and cannot be used for {stateType.FullName}";

            throw new PersistenceConfigurationException(
                $"Event {role} is bound to {bound.Entry.DisplayName} of another persistence catalog{reason}. Bind all the stores to the same catalog"
            );
        }
    }

    static StateProfile GetProfile(StoreEntry entry, Type stateType)
        => entry.GetProfile(stateType)
         ?? throw new PersistenceConfigurationException(
                $"{stateType.FullName} is not declared in {entry.DisplayName}, declare it there or use a store that has the declaration"
            );

    static PersistenceConfigurationException NoStream(Type stateType, Type idType, string place)
        => new($"Cannot get the stream of {stateType.FullName}, {idType.FullName} has no stream declaration in {place}. Declare it using Stream<{idType.Name}>");
}
