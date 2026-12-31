// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using Eventuous.Sql.Base.Migrations;
using Microsoft.Extensions.Logging;

namespace Eventuous.Sqlite;

/// <summary>
/// Runs schema migrations in SQLite. It needs no separate lock, because its transactions take the write lock when they start.
/// </summary>
sealed class SqliteSchemaMigrator(string schema, SchemaScripts scripts, ILogger? log) : SchemaMigrator(schema, scripts, log) {
    protected override string VersionTable { get; } = $"{schema}_schema_versions";

    protected override async Task<bool> VersionTableExists(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken) {
        // Table names aren't case-sensitive in SQLite, but comparing strings is
        await using var command = CreateCommand(
            connection,
            transaction,
            "SELECT EXISTS(SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = @name COLLATE NOCASE)"
        );

        var name = command.CreateParameter();
        name.ParameterName = "@name";
        name.Value         = VersionTable;
        command.Parameters.Add(name);

        return await command.ExecuteScalarAsync(cancellationToken).NoContext() is 1L;
    }
}
