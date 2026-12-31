// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sql.Base.Migrations;
using Microsoft.Extensions.Logging;

namespace Eventuous.SqlServer;

public class Schema(string schema = Schema.DefaultSchema) {
    public const string DefaultSchema = "eventuous";

    public readonly string AppendEvents        = $"{schema}.append_events";
    public readonly string AppendOrderedEvents = $"{schema}.append_ordered_events";
    public readonly string ReadStreamForwards  = $"{schema}.read_stream_forwards";
    public readonly string ReadStreamBackwards = $"{schema}.read_stream_backwards";
    public readonly string ReadStreamSub       = $"{schema}.read_stream_sub";
    public readonly string ReadAllForwards     = $"{schema}.read_all_forwards";
    public readonly string CheckStream         = $"{schema}.check_stream";
    public readonly string StreamExists        = $"SELECT CAST(IIF(EXISTS(SELECT 1 FROM {schema}.Streams WHERE StreamName = (@name)), 1, 0) AS BIT)";
    public readonly string TruncateStream      = $"{schema}.truncate_stream";
    public readonly string TryInsertTombstone  = $"{schema}.try_insert_tombstone";
    public readonly string GetCheckpointSql    = $"SELECT Position FROM {schema}.Checkpoints where Id=(@checkpointId)";
    public readonly string AddCheckpointSql    = $"INSERT INTO {schema}.Checkpoints (Id) VALUES ((@checkpointId))";
    public readonly string UpdateCheckpointSql = $"UPDATE {schema}.Checkpoints set Position=(@position) where Id=(@checkpointId)";

    static readonly SchemaScripts EmbeddedScripts = SchemaScripts.Load(typeof(Schema).Assembly);

    readonly SchemaScripts _scripts = EmbeddedScripts;

    internal Schema(string schema, SchemaScripts scripts) : this(schema) => _scripts = scripts;

    public string SchemaName => schema;

    /// <summary>
    /// Creates the database schema, or upgrades it to the version that the application needs. It runs in one transaction and
    /// is safe to run again. A database with a newer version isn't changed.
    /// </summary>
    /// <remarks>
    /// The login needs permission to change the schema, and to SELECT from and INSERT into the SchemaVersions table.
    /// The db_ddladmin role doesn't include the last two, so a member of db_owner is the simplest choice.
    /// </remarks>
    /// <param name="connectionString">Connection string</param>
    /// <param name="log">Logger</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [PublicAPI]
    public async Task CreateSchema(string connectionString, ILogger<Schema>? log, CancellationToken cancellationToken) {
        await using var connection = await ConnectionFactory.GetConnection(connectionString, cancellationToken).NoContext();

        await new SqlServerSchemaMigrator(schema, _scripts, log).Migrate(connection, cancellationToken).NoContext();
    }

    /// <summary>
    /// Checks that the database has the schema version that the application needs, without running any scripts.
    /// A newer version is accepted.
    /// </summary>
    /// <param name="connectionString">Connection string</param>
    /// <param name="log">Logger</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="Sql.Base.SchemaVersionException">The database is older, has no version, or its version can't be read</exception>
    [PublicAPI]
    public async Task CheckVersion(string connectionString, ILogger<Schema>? log, CancellationToken cancellationToken) {
        await using var connection = await ConnectionFactory.GetConnection(connectionString, cancellationToken).NoContext();

        await new SqlServerSchemaMigrator(schema, _scripts, log).CheckVersion(connection, cancellationToken).NoContext();
    }
}
