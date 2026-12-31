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

    [PublicAPI]
    public async Task CreateSchema(string connectionString, ILogger<Schema>? log, CancellationToken cancellationToken) {
        await using var connection = await ConnectionFactory.GetConnection(connectionString, cancellationToken).NoContext();

        // Wait for the write lock as long as another instance runs migrations
        connection.DefaultTimeout = 0;

        await new SqliteSchemaMigrator(schema, _scripts, log).Migrate(connection, cancellationToken).NoContext();
    }
}
