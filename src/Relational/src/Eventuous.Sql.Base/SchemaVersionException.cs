// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Sql.Base;

/// <summary>
/// The database schema doesn't have the version that the application needs, or its version can't be read
/// </summary>
public class SchemaVersionException : Exception {
    internal SchemaVersionException(string message, string schema, int? databaseVersion, int requiredVersion, Exception? innerException = null)
        : base(message, innerException) {
        Schema          = schema;
        DatabaseVersion = databaseVersion;
        RequiredVersion = requiredVersion;
    }

    /// <summary>
    /// Name of the schema
    /// </summary>
    public string Schema { get; }

    /// <summary>
    /// Schema version of the database, which is zero without a version. Null when the version couldn't be read.
    /// </summary>
    public int? DatabaseVersion { get; }

    /// <summary>
    /// Schema version that the application needs
    /// </summary>
    public int RequiredVersion { get; }
}
