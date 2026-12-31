// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sql.Base.Migrations;
using Microsoft.Extensions.Logging;

namespace Eventuous.Postgresql;

/// <summary>
/// Instantiate a new Schema object with the specified schema name. The default schema name is "eventuous"
/// </summary>
/// <param name="schema"></param>
public class Schema(string schema = Schema.DefaultSchema) {
    public const string DefaultSchema = "eventuous";

    public static string GetStreamMessageTypeName(string schema = DefaultSchema) => $"{schema}.stream_message";

    public string Name => schema;

    public string StreamMessage       { get; } = GetStreamMessageTypeName(schema);
    public string AppendEvents        { get; } = $"select * from {schema}.append_events(@_stream_name, @_expected_version, @_created, @_messages)";
    public string ReadStreamForwards  { get; } = $"select * from {schema}.read_stream_forwards(@_stream_name, @_from_position, @_count)";
    public string ReadStreamBackwards { get; } = $"select * from {schema}.read_stream_backwards(@_stream_name, @_from_position, @_count)";
    public string ReadStreamSub       { get; } = $"select * from {schema}.read_stream_sub(@_stream_id, @_stream_name, @_from_position, @_count)";
    public string ReadAllForwards     { get; } = $"select * from {schema}.read_all_forwards(@_from_position, @_count)";
    public string CheckStream         { get; } = $"select * from {schema}.check_stream(@_stream_name, @_expected_version)";
    public string StreamExists        { get; } = $"select exists (select 1 from {schema}.streams where stream_name = (@name))";
    public string TruncateStream      { get; } = $"select * from {schema}.truncate_stream(@_stream_name, @_expected_version, @_position)";
    public string GetCheckpointSql    { get; } = $"select position from {schema}.checkpoints where id=(@checkpointId)";
    public string AddCheckpointSql    { get; } = $"insert into {schema}.checkpoints (id) values (@checkpointId)";
    public string UpdateCheckpointSql { get; } = $"update {schema}.checkpoints set position=(@position) where id=(@checkpointId)";
    public string TryInsertTombstone  { get; } = $"select {schema}.try_insert_tombstone(@_gap_position, @_stream_name, @_type, @_id)";

    static readonly SchemaScripts EmbeddedScripts = SchemaScripts.Load(typeof(Schema).Assembly);

    readonly SchemaScripts _scripts = EmbeddedScripts;

    internal Schema(string schema, SchemaScripts scripts) : this(schema) => _scripts = scripts;

    /// <summary>
    /// Creates the database schema, or upgrades it to the version that the application needs. It runs in one transaction and
    /// is safe to run again. A database with a newer version isn't changed.
    /// </summary>
    /// <param name="dataSource">Data source</param>
    /// <param name="log">Logger</param>
    /// <param name="cancellationToken">Cancellation token</param>
    public async Task CreateSchema(NpgsqlDataSource dataSource, ILogger<Schema>? log, CancellationToken cancellationToken = default) {
        // Loading the types needs a connection too, and the pool might only allow one
        await using (var connection = await dataSource.OpenConnectionAsync(cancellationToken).NoContext()) {
            await new PostgresSchemaMigrator(schema, _scripts, log).Migrate(connection, cancellationToken).NoContext();
        }

        await dataSource.ReloadTypesAsync(cancellationToken).NoContext();
    }

    /// <summary>
    /// Checks that the database has the schema version that the application needs, without running any scripts.
    /// A newer version is accepted.
    /// </summary>
    /// <param name="dataSource">Data source</param>
    /// <param name="log">Logger</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="Sql.Base.SchemaVersionException">The database is older, has no version, or its version can't be read</exception>
    public async Task CheckVersion(NpgsqlDataSource dataSource, ILogger<Schema>? log, CancellationToken cancellationToken = default) {
        await using var connection = await dataSource.OpenConnectionAsync(cancellationToken).NoContext();

        await new PostgresSchemaMigrator(schema, _scripts, log).CheckVersion(connection, cancellationToken).NoContext();
    }
}
