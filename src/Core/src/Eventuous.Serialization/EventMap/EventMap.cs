// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;

namespace Eventuous;

/// <summary>
/// Immutable conversion rules between stored contracts and domain events.
/// Types are matched by their exact runtime type, so a converter must return exactly its declared type.
/// A conversion runs once: conversions are never chained.
/// </summary>
[PublicAPI]
public sealed class EventMap {
    readonly FrozenDictionary<Type, Writer> _writers;
    readonly FrozenDictionary<Type, Reader> _readers;
    readonly FrozenSet<Type>                _produced;

    internal EventMap(Dictionary<Type, Writer> writers, Dictionary<Type, Reader> readers) {
        _writers  = writers.ToFrozenDictionary();
        _readers  = readers.ToFrozenDictionary();
        _produced = readers.Values.Select(x => x.DomainType).ToFrozenSet();
    }

    /// <summary>
    /// Creates an event map. Creating a map registers nothing, see <see cref="RegisterTypes(ITypeMapper)"/>.
    /// </summary>
    /// <param name="configure">Function that declares the conversion rules</param>
    /// <returns>New event map</returns>
    /// <exception cref="ArgumentException">Thrown if a name is blank or if rules conflict with each other</exception>
    public static EventMap Create(Action<EventMapBuilder> configure) {
        ArgumentNullException.ThrowIfNull(configure);

        var builder = new EventMapBuilder();
        configure(builder);

        return builder.Build();
    }

    /// <summary>
    /// Converts a domain event to the contract to be stored.
    /// </summary>
    /// <param name="domainEvent">Domain event</param>
    /// <returns>Stored contract, or the event itself if no rule converts it</returns>
    /// <exception cref="EventMappingException">Thrown if the event is a stored contract that the map reads as another type,
    /// if the event type is only produced by reading a stored contract, or if the conversion fails</exception>
    public object ToStored(object domainEvent) {
        ArgumentNullException.ThrowIfNull(domainEvent);

        var type = domainEvent.GetType();

        if (_writers.TryGetValue(type, out var writer)) {
            return writer.Convert == null ? domainEvent : Convert(writer.Convert, domainEvent, writer.StoredType);
        }

        // The state never handles this contract, so storing it would change the state only on the next load
        if (_readers.TryGetValue(type, out var reader) && reader.DomainType != type) {
            throw new EventMappingException(
                type,
                reader.DomainType,
                $"it is a stored contract and cannot be emitted as an event, emit {reader.DomainType.FullName} instead"
            );
        }

        if (!_produced.Contains(type)) return domainEvent;

        var storedType = _readers.First(x => x.Value.DomainType == type).Key;

        throw new EventMappingException(type, storedType, "the event map can only read this event, it has no writer for it");
    }

    /// <summary>
    /// Converts a stored contract to the domain event.
    /// </summary>
    /// <param name="storedEvent">Stored contract</param>
    /// <returns>Domain event, or the contract itself if no rule converts it</returns>
    /// <exception cref="EventMappingException">Thrown if the conversion fails</exception>
    public object ToDomain(object storedEvent) {
        ArgumentNullException.ThrowIfNull(storedEvent);

        return _readers.TryGetValue(storedEvent.GetType(), out var reader) && reader.Convert != null
            ? Convert(reader.Convert, storedEvent, reader.DomainType)
            : storedEvent;
    }

    /// <summary>
    /// Checks if the map has a rule to write the domain event type.
    /// </summary>
    /// <param name="domainType">Domain event type</param>
    public bool CanWrite(Type domainType) => _writers.ContainsKey(domainType);

    /// <summary>
    /// Checks if reading some stored contract yields the domain event type.
    /// </summary>
    /// <param name="domainType">Domain event type</param>
    public bool Produces(Type domainType) => _produced.Contains(domainType);

    /// <summary>
    /// Gets the domain event type that a stored contract is read as, or null if the map has no rule to read it.
    /// </summary>
    internal Type? GetDomainType(Type storedType) => _readers.TryGetValue(storedType, out var reader) ? reader.DomainType : null;

    /// <summary>
    /// Gets the contract that a domain event type is stored as, or null if the map has no rule to write it.
    /// </summary>
    internal Type? GetStoredType(Type domainType) => _writers.TryGetValue(domainType, out var writer) ? writer.StoredType : null;

    /// <summary>
    /// Registers the names of stored contracts. A <see cref="TypeMapper"/> gets the types added,
    /// any other mapper is only checked to know them already.
    /// The operation isn't atomic: types added before a conflict is found stay registered.
    /// </summary>
    /// <param name="typeMapper">Type mapper used by the event serializer</param>
    /// <exception cref="ArgumentException">Thrown if a name or a type conflicts with an existing registration,
    /// or if a type has no name</exception>
    public void RegisterTypes(ITypeMapper typeMapper) {
        ArgumentNullException.ThrowIfNull(typeMapper);

        RegisterTypes(typeMapper, true);
        RegisterTypes(typeMapper, false);
    }

    /// <summary>
    /// Stored contracts of all the rules.
    /// </summary>
    internal IEnumerable<Type> StoredTypes => _readers.Keys;

    /// <summary>
    /// Rules to read stored contracts, by the stored type.
    /// </summary>
    internal IReadOnlyDictionary<Type, Reader> Readers => _readers;

    /// <summary>
    /// Registers either the contracts that have a name in the map, or the ones that get it elsewhere. Another map can be the one
    /// that names them, so with several maps, the named contracts of all the maps go first.
    /// </summary>
    /// <param name="typeMapper">Type mapper</param>
    /// <param name="named">True for the contracts that have a name in the map</param>
    /// <param name="onConflict">Gets the reason why a contract can't be registered, then the others still are. Without it, the first conflict is thrown.</param>
    internal void RegisterTypes(ITypeMapper typeMapper, bool named, Action<ArgumentException>? onConflict = null) {
        // Each stored type has exactly one reader
        foreach (var (storedType, reader) in _readers.Where(x => x.Value.Name != null == named)) {
            try {
                Register(storedType, reader.Name);
            } catch (ArgumentException e) when (onConflict != null) {
                onConflict(e);
            }
        }

        return;

        void Register(Type storedType, string? name) {
            if (typeMapper is TypeMapper mapper) {
                // Without a name, an existing registration wins over the attribute
                if (name != null || !mapper.TryGetTypeName(storedType, out _)) mapper.AddType(storedType, name);
            }
            else {
                Verify(typeMapper, storedType, name);
            }
        }
    }

    /// <summary>
    /// Checks if the type mapper knows the stored contract in both directions, by the given name or by any name if it's null.
    /// </summary>
    internal static bool IsRegistered(ITypeMapper typeMapper, Type storedType, string? name)
        => typeMapper.TryGetTypeName(storedType, out var registeredName)
         && (name == null || name == registeredName)
         && typeMapper.TryGetType(registeredName, out var registeredType)
         && registeredType == storedType;

    static void Verify(ITypeMapper typeMapper, Type storedType, string? name) {
        if (IsRegistered(typeMapper, storedType, name)) return;

        var expected = name == null ? "a name" : $"the name {name}";

        throw new ArgumentException(
            $"Type {storedType.FullName} must be registered with {expected} in both directions, and {typeMapper.GetType().Name} cannot be changed",
            nameof(typeMapper)
        );
    }

    static object Convert(Func<object, object?> convert, object source, Type targetType) {
        object? result;

        try {
            result = convert(source);
        } catch (Exception e) {
            throw new EventMappingException(source.GetType(), targetType, "the converter failed", e);
        }

        if (result == null) throw new EventMappingException(source.GetType(), targetType, "the converter returned null");

        // A subtype would be serialized under another name, or skipped by state handlers
        if (result.GetType() != targetType) {
            throw new EventMappingException(source.GetType(), targetType, $"the converter returned {result.GetType().FullName}");
        }

        return result;
    }

    // A null converter means the stored contract is the domain event
    internal readonly record struct Writer(Type StoredType, Func<object, object?>? Convert);

    internal readonly record struct Reader(Type DomainType, Func<object, object?>? Convert, string? Name);
}
