// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using Eventuous.Sql.Base.Migrations;
using Microsoft.Extensions.Logging;

namespace Eventuous.Postgresql;

/// <summary>
/// Runs schema migrations in PostgreSQL. An advisory lock on the whole database makes other instances wait, as the schema might not exist yet.
/// </summary>
sealed class PostgresSchemaMigrator(string schema, SchemaScripts scripts, ILogger? log) : SchemaMigrator(schema, scripts, log) {
    const string LockKey = "hashtext('eventuous_schema')";

    protected override string VersionTable { get; } = $"{schema}.schema_versions";

    // Without USAGE on the schema, SELECT on the table isn't enough
    protected override string PermissionAdvice { get; } = $"Grant USAGE on schema {schema} and SELECT on {schema}.schema_versions to the application's user.";

    protected override bool IsPermissionDenied(DbException exception) => exception.SqlState == PostgresErrorCodes.InsufficientPrivilege;

    protected override async Task AcquireLock(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken) {
        await using var tryLock = CreateCommand(connection, transaction, $"select pg_try_advisory_xact_lock({LockKey})");

        if (await tryLock.ExecuteScalarAsync(cancellationToken).NoContext() is true) return;

        LogWaiting();
        await using var waitForLock = CreateCommand(connection, transaction, $"select pg_advisory_xact_lock({LockKey})");
        await waitForLock.ExecuteNonQueryAsync(cancellationToken).NoContext();
    }

    protected override async Task<bool> VersionTableExists(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken) {
        // Converts the name to lower case, as PostgreSQL does with the unquoted names in the scripts
        await using var command = CreateCommand(connection, transaction, $"select to_regclass('{VersionTable}') is not null");

        return await command.ExecuteScalarAsync(cancellationToken).NoContext() is true;
    }
}
