// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;

namespace Eventuous.Spyglass.Components;

/// <summary>A registered aggregate or, when AggregateType is null, a standalone state.</summary>
[PublicAPI]
public record InspectorType(Guid Id, string? AggregateType, string StateType, IReadOnlyList<string> Methods, IReadOnlyList<string> Events);

[PublicAPI]
public record InspectorEvent(string EventType, JsonElement Payload);

/// <summary>State after the requested event and the complete history, oldest event first.</summary>
[PublicAPI]
public record InspectorSnapshot(JsonElement State, IReadOnlyList<InspectorEvent> Events);

/// <summary>Load by service-local type and entity ID. Versions start at zero. Use -1 for the latest state.</summary>
[PublicAPI]
public delegate Task<InspectorSnapshot> InspectorLoad(Guid typeId, string entityId, int version, CancellationToken cancellationToken);

/// <summary>A load failure with a message explicitly intended for display. Do not include credentials or raw service responses.</summary>
[PublicAPI]
public sealed class InspectorLoadException(string message, Exception? innerException = null) : Exception(message, innerException);
