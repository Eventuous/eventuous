// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;

namespace Eventuous.Postgresql;

// Attach identities only to data sources built by a known-equivalent registration.
// Weak keys avoid extending data-source lifetimes; unregistered sources remain independent.
static class PostgresSourceIdentity {
    static readonly ConditionalWeakTable<NpgsqlDataSource, Identity> Identities = new();

    public static void Register(NpgsqlDataSource source, object registration, string connectionString)
        => Identities.Add(source, new(registration, connectionString));

    public static object Get(NpgsqlDataSource source)
        => Identities.TryGetValue(source, out var identity) ? identity : source;

    // The connection string can contain credentials: compare it, but never expose or format it.
    sealed class Identity(object registration, string connectionString) : IEquatable<Identity> {
        readonly object _registration     = registration;
        readonly string _connectionString = connectionString;

        public bool Equals(Identity? other)
            => other is not null && ReferenceEquals(_registration, other._registration) && _connectionString == other._connectionString;

        public override bool Equals(object? obj) => Equals(obj as Identity);

        public override int GetHashCode() => HashCode.Combine(_registration, _connectionString);

        public override string ToString() => $"{nameof(PostgresSourceIdentity)} {{ redacted }}";
    }
}
