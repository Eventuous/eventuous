// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions;

using Context;
using Diagnostics;

public abstract class BaseEventHandler : IEventHandler {
    protected BaseEventHandler() => DiagnosticName = GetType().Name;

    public string DiagnosticName { get; }

    public abstract ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context);

    /// <summary>
    /// Writes a warning if the handler can never get events of the given type, because the type has no registered name, or
    /// because an event map of the subscription converts it to another type. Call it when registering a typed handler.
    /// </summary>
    /// <param name="typeMapper">Type mapper to look for the name</param>
    /// <typeparam name="T">Event type</typeparam>
    protected static void CheckHandledType<T>(ITypeMapper typeMapper) where T : class {
        var maps = VisibleEventMaps.Current;

        // Events made by a map need no name, as they aren't stored
        if (maps?.Produces(typeof(T)) == true) return;

        if (maps?.GetConvertedType(typeof(T)) is { } converted) {
            SubscriptionsEventSource.Log.HandledTypeIsConverted(typeof(T), converted);

            return;
        }

        if (!typeMapper.TryGetTypeName<T>(out _)) SubscriptionsEventSource.Log.MessageTypeNotRegistered<T>();
    }
}
