// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using System.Globalization;
using Eventuous.Sql.Base.Migrations;
using Microsoft.Extensions.Logging;

namespace Eventuous.SqlServer;

/// <summary>
/// Runs schema migrations in SQL Server. An application lock on the whole database makes other instances wait, as the schema might not exist yet.
/// </summary>
sealed class SqlServerSchemaMigrator(string schema, SchemaScripts scripts, ILogger? log) : SchemaMigrator(schema, scripts, log) {
    const int PermissionDenied       = 229;
    const int ColumnPermissionDenied = 230;
    const int LockTimedOut           = -1;

    protected override string VersionTable { get; } = $"{schema}.SchemaVersions";

    // SQL Server hides the table from users without permissions on it
    protected override string MissingVersionHint => $" If the scripts have already run, grant SELECT on {VersionTable} to the application's user.";

    protected override bool IsPermissionDenied(DbException exception) => exception is SqlException { Number: PermissionDenied or ColumnPermissionDenied };

    protected override async Task AcquireLock(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken) {
        var result = await GetLock(0).NoContext();

        if (result == LockTimedOut) {
            LogWaiting();
            // Without a time limit
            result = await GetLock(-1).NoContext();
        }

        // The procedure returns errors, such as being a deadlock victim, instead of throwing them
        if (result < 0) throw new InvalidOperationException($"Unable to get the lock for the schema migration, sp_getapplock returned {result}");

        return;

        async Task<int> GetLock(int timeout) {
            await using var command = CreateCommand(
                connection,
                transaction,
                $"""
                 DECLARE @result INT;
                 EXEC @result = sp_getapplock
                     @Resource = N'Eventuous_schema', @LockMode = 'Exclusive', @LockOwner = 'Transaction', @LockTimeout = {timeout};
                 SELECT @result;
                 """
            );

            return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).NoContext(), CultureInfo.InvariantCulture);
        }
    }

    protected override async Task<bool> VersionTableExists(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken) {
        await using var command = CreateCommand(connection, transaction, $"SELECT OBJECT_ID('{VersionTable}', 'U')");

        return await command.ExecuteScalarAsync(cancellationToken).NoContext() is int;
    }
}
