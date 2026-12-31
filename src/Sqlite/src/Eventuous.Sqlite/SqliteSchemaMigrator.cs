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
    // SQLITE_BUSY
    const int DatabaseIsLocked = 5;

    protected override string VersionTable { get; } = $"{schema}_schema_versions";

    // SQLite has no permissions
    protected override bool IsPermissionDenied(DbException exception) => false;

    /// <summary>
    /// Waits for the write lock as long as another instance holds it. SQLite blocks the thread and ignores the cancellation token
    /// while it waits, so the wait is split into short attempts.
    /// </summary>
    protected override async ValueTask<DbTransaction> BeginTransaction(DbConnection connection, CancellationToken cancellationToken) {
        var sqliteConnection = (SqliteConnection)connection;
        var waiting          = false;

        while (true) {
            cancellationToken.ThrowIfCancellationRequested();
            sqliteConnection.DefaultTimeout = 1;

            try {
                var transaction = await sqliteConnection.BeginTransactionAsync(cancellationToken).NoContext();
                // The commit uses this timeout too, and nothing in the transaction should have a limit
                sqliteConnection.DefaultTimeout = 0;

                return transaction;
            } catch (SqliteException e) when (e.SqliteErrorCode == DatabaseIsLocked) {
                // Another instance still holds the lock
                if (!waiting) Log?.LogInformation("Waiting for another instance to finish");
                waiting = true;
            }
        }
    }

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
