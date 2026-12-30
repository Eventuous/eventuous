// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;

namespace Eventuous.Spyglass.Client;

/// <summary>A service-local registry entry. Standalone states have no aggregate type.</summary>
[PublicAPI]
public sealed record SpyglassEntry(Guid Id, string StateType, IReadOnlyList<string> Methods, IReadOnlyList<string> Events, string? AggregateType = null);

/// <summary>The state reconstructed at the requested version and the full event history in stream order.</summary>
[PublicAPI]
public sealed record SpyglassSnapshot(JsonElement State, IReadOnlyList<SpyglassEvent> Events);

[PublicAPI]
public sealed record SpyglassEvent(string EventType, JsonElement Payload);
