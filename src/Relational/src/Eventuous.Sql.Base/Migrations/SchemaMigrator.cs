// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Eventuous.Sql.Base.Migrations;

/// <summary>
/// Brings the schema of a store to the version of its scripts
/// </summary>
abstract class SchemaMigrator(string schema, SchemaScripts scripts, ILogger? log) {
    /// <summary>
    /// Runs the missing migrations and all the routines in one transaction, which is committed when the call returns.
    /// It changes nothing if the database is newer than the scripts.
    /// </summary>
    public async Task Migrate(DbConnection connection, CancellationToken cancellationToken) {
        log?.LogInformation("Creating schema {Schema}", schema);

        await using var transaction = await BeginTransaction(connection, cancellationToken).NoContext();

        try {
            await AcquireLock(connection, transaction, cancellationToken).NoContext();
            var version = await ReadVersion(connection, transaction, cancellationToken).NoContext();

            if (version > scripts.Version) {
                log?.LogWarning(
                    "Schema {Schema} has version {DatabaseVersion}, which is newer than version {Version} of this application. It won't be changed.",
                    schema,
                    version,
                    scripts.Version
                );

                return;
            }

            foreach (var migration in scripts.Migrations.Where(x => x.Version > version)) {
                await Execute($"{migration.Version} {migration.Name}", migration.Sql).NoContext();
                var recorded = await ReadVersion(connection, transaction, cancellationToken).NoContext();

                if (recorded != migration.Version) {
                    throw new InvalidOperationException(
                        $"Migration {migration.Version} {migration.Name} must record its version in {VersionTable}, but the version there is {recorded}"
                    );
                }
            }

            foreach (var routine in scripts.Routines) {
                await Execute(routine.Name, routine.Sql).NoContext();
            }

            await transaction.CommitAsync(cancellationToken).NoContext();
        } catch (Exception e) {
            log?.LogCritical(e, "Unable to initialize the database schema");
            await Rollback().NoContext();

            throw;
        }

        log?.LogInformation("Database schema initialized");

        return;

        async Task Execute(string name, string sql) {
            log?.LogInformation("Executing {Script}", name);
            await using var command = CreateCommand(connection, transaction, sql.Replace("__schema__", schema));
            await command.ExecuteNonQueryAsync(cancellationToken).NoContext();
        }

        async Task Rollback() {
            try {
                // Roll back even when the migration was cancelled
                await transaction.RollbackAsync(CancellationToken.None).NoContext();
            } catch (Exception e) {
                // The database might have ended the transaction already. The caller needs the original error.
                log?.LogError(e, "Unable to roll back the schema transaction");
            }
        }
    }

    /// <summary>
    /// Reads the schema version, which is zero without a version table or without rows in it
    /// </summary>
    public async Task<int> ReadVersion(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken) {
        if (!await VersionTableExists(connection, transaction, cancellationToken).NoContext()) return 0;

        await using var command = CreateCommand(connection, transaction, $"SELECT COALESCE(MAX(Version), 0) FROM {VersionTable}");

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).NoContext(), CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// Name of the version table, with the schema or prefix
    /// </summary>
    protected abstract string VersionTable { get; }

    /// <summary>
    /// Starts the migration transaction
    /// </summary>
    protected virtual ValueTask<DbTransaction> BeginTransaction(DbConnection connection, CancellationToken cancellationToken)
        => connection.BeginTransactionAsync(cancellationToken);

    /// <summary>
    /// Takes a lock that other instances wait for, and holds it until the transaction ends
    /// </summary>
    protected virtual Task AcquireLock(DbConnection connection, DbTransaction transaction, CancellationToken cancellationToken) => Task.CompletedTask;

    protected abstract Task<bool> VersionTableExists(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken);

    /// <summary>
    /// Creates a command. Within the migration transaction it has no time limit, as migrations of large tables can take long.
    /// </summary>
    protected static DbCommand CreateCommand(DbConnection connection, DbTransaction? transaction, string sql) {
        var command = connection.CreateCommand();
        command.CommandText = sql;

        if (transaction != null) {
            command.Transaction    = transaction;
            command.CommandTimeout = 0;
        }

        return command;
    }
}
