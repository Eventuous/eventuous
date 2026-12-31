// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data.Common;
using System.Globalization;
using Microsoft.Extensions.Logging;

namespace Eventuous.Sql.Base.Migrations;

/// <summary>
/// Brings the schema of a store to the version of its scripts
/// </summary>
/// <remarks>
/// The stores are separate packages that use this internal class, and an application can combine an older store with a newer
/// version of this package. In 1.x, new members must be virtual, not abstract, and signatures can't change.
/// </remarks>
abstract class SchemaMigrator(string schema, SchemaScripts scripts, ILogger? log) {
    protected ILogger? Log { get; } = log;

    /// <summary>
    /// Runs the missing migrations and all the routines in one transaction, which is committed when the call returns.
    /// It changes nothing if the database is newer than the scripts.
    /// </summary>
    public async Task Migrate(DbConnection connection, CancellationToken cancellationToken) {
        Log?.LogInformation("Creating schema {Schema}", schema);

        DbTransaction started;

        try {
            started = await BeginTransaction(connection, cancellationToken).NoContext();
        } catch (Exception e) {
            LogFailure(e, cancellationToken);

            throw;
        }

        await using var transaction = started;

        try {
            await AcquireLock(connection, transaction, cancellationToken).NoContext();
            var version = await ReadVersion(connection, transaction, cancellationToken).NoContext();

            if (version > scripts.Version) {
                Log?.LogWarning(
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
            LogFailure(e, cancellationToken);
            await Rollback().NoContext();

            throw;
        }

        Log?.LogInformation("Database schema initialized");

        return;

        async Task Execute(string name, string sql) {
            Log?.LogInformation("Executing {Script}", name);
            await using var command = CreateCommand(connection, transaction, sql.Replace("__schema__", schema));
            await command.ExecuteNonQueryAsync(cancellationToken).NoContext();
        }

        async Task Rollback() {
            try {
                // Roll back even when the migration was cancelled
                await transaction.RollbackAsync(CancellationToken.None).NoContext();
            } catch (Exception e) {
                // The database might have ended the transaction already. The caller needs the original error.
                Log?.LogError(e, "Unable to roll back the schema transaction");
            }
        }
    }

    /// <summary>
    /// Checks that the database has at least the version of the scripts, without changing it
    /// </summary>
    /// <exception cref="SchemaVersionException">The database is older, has no version, or its version can't be read</exception>
    public async Task CheckVersion(DbConnection connection, CancellationToken cancellationToken) {
        int? version;

        try {
            version = await FindVersion(connection, null, cancellationToken).NoContext();
        } catch (DbException e) when (IsPermissionDenied(e)) {
            throw new SchemaVersionException(
                $"Unable to read the version of database schema '{schema}'. {PermissionAdvice}",
                schema,
                null,
                scripts.Version,
                e
            );
        }

        if (version == null) throw Outdated("no version", 0, MissingVersionHint);
        if (version < scripts.Version) throw Outdated($"version {version}", version.Value, "");

        if (version > scripts.Version) {
            Log?.LogWarning(
                "Schema {Schema} has version {DatabaseVersion}, which is newer than version {Version} of this application",
                schema,
                version,
                scripts.Version
            );
        }

        return;

        SchemaVersionException Outdated(string actual, int databaseVersion, string hint)
            => new(
                $"Database schema '{schema}' has {actual}, but the application needs version {scripts.Version}. "
              + $"Run Schema.CreateSchema from a deployment step, or set InitializeDatabase to true.{hint}",
                schema,
                databaseVersion,
                scripts.Version
            );
    }

    /// <summary>
    /// Reads the schema version, which is zero without a version table or without rows in it
    /// </summary>
    public async Task<int> ReadVersion(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken)
        => await FindVersion(connection, transaction, cancellationToken).NoContext() ?? 0;

    // Null without a version table
    async Task<int?> FindVersion(DbConnection connection, DbTransaction? transaction, CancellationToken cancellationToken) {
        if (!await VersionTableExists(connection, transaction, cancellationToken).NoContext()) return null;

        await using var command = CreateCommand(connection, transaction, $"SELECT COALESCE(MAX(Version), 0) FROM {VersionTable}");

        return Convert.ToInt32(await command.ExecuteScalarAsync(cancellationToken).NoContext(), CultureInfo.InvariantCulture);
    }

    void LogFailure(Exception exception, CancellationToken cancellationToken) {
        if (cancellationToken.IsCancellationRequested) {
            Log?.LogInformation(exception, "Schema initialization was cancelled");
        }
        else {
            Log?.LogCritical(exception, "Unable to initialize the database schema");
        }
    }

    /// <summary>
    /// Tells that another instance holds the lock, so this one has to wait
    /// </summary>
    protected void LogWaiting() => Log?.LogInformation("Waiting for another instance before creating schema {Schema}", schema);

    /// <summary>
    /// Text added to the error about a database without a version. It starts with a space.
    /// </summary>
    protected virtual string MissingVersionHint => "";

    /// <summary>
    /// Tells which permissions the application's user needs to read the version
    /// </summary>
    protected virtual string PermissionAdvice => $"Grant SELECT on {VersionTable} to the application's user.";

    /// <summary>
    /// Tells if the database refused to read the version because of missing permissions
    /// </summary>
    protected abstract bool IsPermissionDenied(DbException exception);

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
