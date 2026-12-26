// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Sql.Base.Subscriptions;

/// <summary>
/// Opaque end-of-stream source key. Parts can contain credentials, such as a connection string,
/// so they only take part in equality and are never exposed or formatted.
/// </summary>
sealed class EndOfStreamSourceKey(object?[] parts) : IEquatable<EndOfStreamSourceKey> {
    readonly object?[] _parts = parts;

    public bool Equals(EndOfStreamSourceKey? other) => other is not null && _parts.AsSpan().SequenceEqual(other._parts);

    public override bool Equals(object? obj) => Equals(obj as EndOfStreamSourceKey);

    public override int GetHashCode() {
        var hash = new HashCode();
        foreach (var part in _parts) hash.Add(part);

        return hash.ToHashCode();
    }

    public override string ToString() => $"{nameof(EndOfStreamSourceKey)} {{ redacted }}";
}
