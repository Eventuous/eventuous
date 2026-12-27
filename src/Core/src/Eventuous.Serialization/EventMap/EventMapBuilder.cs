// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Declares the rules of an <see cref="EventMap"/>. A domain event type can have one writer,
/// and a stored type can have one reader and one name.
/// </summary>
[PublicAPI]
public sealed class EventMapBuilder {
    readonly Dictionary<Type, EventMap.Writer> _writers = new();
    readonly Dictionary<Type, EventMap.Reader> _readers = new();
    readonly Dictionary<string, Type>          _names   = new();

    internal EventMapBuilder() { }

    /// <summary>
    /// Declares a domain event that is stored as is. Repeating the same rule has no effect.
    /// </summary>
    /// <param name="name">Stored type name</param>
    /// <typeparam name="T">Event type</typeparam>
    public EventMapBuilder Map<T>(string name) where T : class {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        var type = typeof(T);

        // Only rules declared by this method have no converter
        if (_readers.TryGetValue(type, out var existing) && existing.Convert == null && existing.Name == name) return this;

        AddWriter(type, new(type, null));
        AddReader(type, new(type, null, name));

        return this;
    }

    /// <summary>
    /// Declares how a domain event is written to and read from a stored contract.
    /// </summary>
    /// <param name="name">Stored type name</param>
    /// <param name="toStored">Converts the domain event to the stored contract</param>
    /// <param name="toDomain">Converts the stored contract to the domain event</param>
    /// <typeparam name="TDomain">Domain event type</typeparam>
    /// <typeparam name="TStored">Stored contract type</typeparam>
    public EventMapBuilder Map<TDomain, TStored>(string name, Func<TDomain, TStored> toStored, Func<TStored, TDomain> toDomain)
        where TDomain : class where TStored : class {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return AddMap(name, toStored, toDomain);
    }

    /// <summary>
    /// Declares how a domain event is written to and read from a stored contract, which gets its name elsewhere.
    /// </summary>
    /// <param name="toStored">Converts the domain event to the stored contract</param>
    /// <param name="toDomain">Converts the stored contract to the domain event</param>
    /// <typeparam name="TDomain">Domain event type</typeparam>
    /// <typeparam name="TStored">Stored contract type</typeparam>
    public EventMapBuilder Map<TDomain, TStored>(Func<TDomain, TStored> toStored, Func<TStored, TDomain> toDomain)
        where TDomain : class where TStored : class
        => AddMap(null, toStored, toDomain);

    /// <summary>
    /// Declares how a stored contract, which is no longer written, is read as a domain event.
    /// </summary>
    /// <param name="name">Stored type name</param>
    /// <param name="toDomain">Converts the stored contract to the domain event</param>
    /// <typeparam name="TStored">Stored contract type</typeparam>
    /// <typeparam name="TDomain">Domain event type</typeparam>
    public EventMapBuilder Read<TStored, TDomain>(string name, Func<TStored, TDomain> toDomain) where TStored : class where TDomain : class {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);

        return AddRead(name, toDomain);
    }

    /// <summary>
    /// Declares how a stored contract, which is no longer written and gets its name elsewhere, is read as a domain event.
    /// </summary>
    /// <param name="toDomain">Converts the stored contract to the domain event</param>
    /// <typeparam name="TStored">Stored contract type</typeparam>
    /// <typeparam name="TDomain">Domain event type</typeparam>
    public EventMapBuilder Read<TStored, TDomain>(Func<TStored, TDomain> toDomain) where TStored : class where TDomain : class
        => AddRead(null, toDomain);

    internal EventMap Build() => new(_writers, _readers);

    EventMapBuilder AddMap<TDomain, TStored>(string? name, Func<TDomain, TStored> toStored, Func<TStored, TDomain> toDomain)
        where TDomain : class where TStored : class {
        ArgumentNullException.ThrowIfNull(toStored);
        ArgumentNullException.ThrowIfNull(toDomain);

        AddWriter(typeof(TDomain), new(typeof(TStored), x => toStored((TDomain)x)));

        return AddRead(name, toDomain);
    }

    EventMapBuilder AddRead<TStored, TDomain>(string? name, Func<TStored, TDomain> toDomain) where TStored : class where TDomain : class {
        ArgumentNullException.ThrowIfNull(toDomain);

        AddReader(typeof(TStored), new(typeof(TDomain), x => toDomain((TStored)x), name));

        return this;
    }

    void AddWriter(Type domainType, EventMap.Writer writer) {
        if (!_writers.TryAdd(domainType, writer)) {
            throw new ArgumentException($"The event map already has a writer for {domainType.FullName}");
        }
    }

    void AddReader(Type storedType, EventMap.Reader reader) {
        if (!_readers.TryAdd(storedType, reader)) {
            throw new ArgumentException($"The event map already has a reader for {storedType.FullName}");
        }

        if (reader.Name != null && !_names.TryAdd(reader.Name, storedType)) {
            throw new ArgumentException($"Name {reader.Name} cannot be used for {storedType.FullName}, it belongs to {_names[reader.Name].FullName}");
        }
    }
}
