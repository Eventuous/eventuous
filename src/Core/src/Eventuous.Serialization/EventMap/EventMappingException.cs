// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Thrown when an <see cref="EventMap"/> cannot convert between a stored contract and a domain event.
/// </summary>
public class EventMappingException : InvalidOperationException {
    internal EventMappingException(Type sourceType, Type targetType, string reason, Exception? innerException = null)
        : base($"Cannot convert {sourceType.FullName} to {targetType.FullName}: {reason}", innerException) { }
}
