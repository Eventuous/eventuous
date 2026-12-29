// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions;

/// <summary>
/// Event maps of one subscription, used as one lookup by the stored type. The result of a conversion is never
/// converted again, also not by another map.
/// </summary>
sealed class EventMapSet {
    readonly HashSet<EventMap>          _maps       = [];
    readonly Dictionary<Type, EventMap> _converters = new();
    readonly HashSet<Type>              _unchanged  = [];

    /// <summary>
    /// Adds a map. Adding the same instance again has no effect.
    /// </summary>
    /// <exception cref="ArgumentException">Thrown if another map reads the same stored type, unless neither of them converts it</exception>
    public void Add(EventMap map) {
        ArgumentNullException.ThrowIfNull(map);

        if (_maps.Contains(map)) return;

        // Checked before anything changes, so a rejected map leaves nothing behind
        foreach (var (storedType, reader) in map.Readers) {
            if (_converters.ContainsKey(storedType) || (reader.Convert != null && _unchanged.Contains(storedType))) {
                throw new ArgumentException($"Another event map of the subscription already reads {storedType.FullName}", nameof(map));
            }
        }

        _maps.Add(map);

        foreach (var (storedType, reader) in map.Readers) {
            if (reader.Convert != null) {
                _converters.Add(storedType, map);
            }
            else {
                _unchanged.Add(storedType);
            }
        }
    }

    /// <summary>
    /// Converts a stored contract to the domain event, or returns it unchanged if no map converts it.
    /// </summary>
    /// <exception cref="EventMappingException">Thrown if the conversion fails</exception>
    public object ToDomain(object stored) => _converters.TryGetValue(stored.GetType(), out var map) ? map.ToDomain(stored) : stored;

    /// <summary>
    /// Checks if reading some stored contract yields the type.
    /// </summary>
    public bool Produces(Type type) => _maps.Any(x => x.Produces(type));

    /// <summary>
    /// Gets the domain event type that a stored contract is converted to, or null if no map converts it.
    /// </summary>
    public Type? GetConvertedType(Type storedType) => _converters.TryGetValue(storedType, out var map) ? map.GetDomainType(storedType) : null;

    /// <summary>
    /// Checks that the type mapper knows all the stored contracts by the names declared in the maps. Events with
    /// an unknown name would be ignored without a trace. It never changes the mapper.
    /// </summary>
    /// <exception cref="InvalidOperationException">Thrown if a name is missing or different</exception>
    public void VerifyNames(ITypeMapper typeMapper, string subscriptionId) {
        foreach (var (storedType, reader) in _maps.SelectMany(x => x.Readers)) {
            if (EventMap.IsRegistered(typeMapper, storedType, reader.Name)) continue;

            var expected = reader.Name == null ? "a name" : $"the name {reader.Name}";

            throw new InvalidOperationException(
                $"Subscription {subscriptionId} uses an event map for {storedType.FullName}, but the type mapper of its serializer "
              + $"doesn't have this type registered with {expected}. Call {nameof(EventMap)}.{nameof(EventMap.RegisterTypes)} "
              + "with that type mapper before the subscription starts."
            );
        }
    }
}
