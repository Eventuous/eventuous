// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sql.Base.Migrations;
using Microsoft.Extensions.Logging;

namespace Eventuous.Sqlite;

[PublicAPI]
public class Schema(string schema = Schema.DefaultSchema) {
    public const string DefaultSchema = "eventuous";

    public readonly string StreamsTable     = $"{schema}_streams";
    public readonly string MessagesTable    = $"{schema}_messages";
    public readonly string CheckpointsTable = $"{schema}_checkpoints";

    public readonly string StreamExists        = $"SELECT EXISTS(SELECT 1 FROM {schema}_streams WHERE stream_name = @name)";
    public readonly string GetCheckpointSql    = $"SELECT position FROM {schema}_checkpoints WHERE id = @checkpointId";
    public readonly string AddCheckpointSql    = $"INSERT INTO {schema}_checkpoints (id) VALUES (@checkpointId)";
    public readonly string UpdateCheckpointSql = $"UPDATE {schema}_checkpoints SET position = @position WHERE id = @checkpointId";

    static readonly SchemaScripts EmbeddedScripts = SchemaScripts.Load(typeof(Schema).Assembly);

    readonly SchemaScripts _scripts = EmbeddedScripts;

    internal Schema(string schema, SchemaScripts scripts) : this(schema) => _scripts = scripts;

    public string SchemaName => schema;

    /// <summary>
    /// Creates the database schema, or upgrades it to the version that the application needs. It runs in one transaction and
    /// is safe to run again. A database with a newer version isn't changed.
    /// </summary>
    /// <param name="connectionString">Connection string</param>
    /// <param name="log">Logger</param>
    /// <param name="cancellationToken">Cancellation token</param>
    [PublicAPI]
    public async Task CreateSchema(string connectionString, ILogger<Schema>? log, CancellationToken cancellationToken) {
        await using var connection = await ConnectionFactory.GetConnection(connectionString, cancellationToken).NoContext();

        await new SqliteSchemaMigrator(schema, _scripts, log).Migrate(connection, cancellationToken).NoContext();
    }

    /// <summary>
    /// Checks that the database has the schema version that the application needs, without running any scripts.
    /// A newer version is accepted.
    /// </summary>
    /// <param name="connectionString">Connection string</param>
    /// <param name="log">Logger</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="Sql.Base.SchemaVersionException">The database is older or has no version</exception>
    [PublicAPI]
    public async Task CheckVersion(string connectionString, ILogger<Schema>? log, CancellationToken cancellationToken) {
        await using var connection = await ConnectionFactory.GetConnection(connectionString, cancellationToken).NoContext();

        await new SqliteSchemaMigrator(schema, _scripts, log).CheckVersion(connection, cancellationToken).NoContext();
    }
}
