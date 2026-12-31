// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.SqlServer;
using Microsoft.Data.SqlClient;

namespace Eventuous.Tests.SqlServer.Store;

[ClassDataSource<StoreFixture>]
public class SchemaTests(StoreFixture fixture) {
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldOmitRedundantStreamIndexAfterRepeatedInitialization(bool legacyIndex) {
        var schema = new Schema(fixture.SchemaName);
        await using var connection = new SqlConnection(fixture.Container.GetConnectionString());
        await connection.OpenAsync();

        if (legacyIndex) {
            await using var legacy = new SqlCommand($"CREATE INDEX IDX_EventsStream ON {schema.SchemaName}.Messages (StreamId);", connection);
            await legacy.ExecuteNonQueryAsync();
        }

        // Exercise the upgrade on a populated table, including an off-row JSON payload.
        await using var seed = new SqlCommand(
            $"""
             INSERT INTO {schema.SchemaName}.Streams (StreamName, [Version]) VALUES (N'preserved-events', 0);
             INSERT INTO {schema.SchemaName}.Messages
                 (MessageId, MessageType, StreamId, StreamPosition, JsonData, JsonMetadata, Created)
             VALUES
                 (NEWID(), N'TestEvent', SCOPE_IDENTITY(), 0, @data, @metadata, SYSUTCDATETIME());
             """,
            connection
        );
        var payload = "{\"value\":\"" + new string('x', 10000) + "\"}";
        seed.Parameters.AddWithValue("@data", payload);
        seed.Parameters.AddWithValue("@metadata", "{}");
        await seed.ExecuteNonQueryAsync();

        await AssertIndexAbsent(!legacyIndex);
        await RunBaseline(connection, schema);
        await AssertIndexAbsent(true);
        await RunBaseline(connection, schema);
        await AssertIndexAbsent(true);

        await using var preserved = new SqlCommand($"SELECT JsonData FROM {schema.SchemaName}.Messages;", connection);
        await Assert.That((string)(await preserved.ExecuteScalarAsync())!).IsEqualTo(payload);

        async Task AssertIndexAbsent(bool absent) {
            await using var index = new SqlCommand(
                $"SELECT COUNT(*) FROM sys.indexes WHERE object_id = OBJECT_ID('{schema.SchemaName}.Messages') AND name = N'IDX_EventsStream';",
                connection
            );
            await Assert.That((int)(await index.ExecuteScalarAsync())!).IsEqualTo(absent ? 0 : 1);
        }
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldCoverStreamLookupAfterRepeatedInitialization(bool legacyConstraint) {
        var schema = new Schema(fixture.SchemaName);
        await using var connection = new SqlConnection(fixture.Container.GetConnectionString());
        await connection.OpenAsync();

        if (legacyConstraint) {
            await using var legacy = new SqlCommand(
                $"""
                 DROP INDEX UQ_StreamName ON {schema.SchemaName}.Streams;
                 ALTER TABLE {schema.SchemaName}.Streams ADD CONSTRAINT UQ_StreamName UNIQUE NONCLUSTERED (StreamName);
                 """,
                connection
            );
            await legacy.ExecuteNonQueryAsync();
        }

        await using var seed = new SqlCommand(
            $"INSERT INTO {schema.SchemaName}.Streams (StreamName, [Version]) OUTPUT INSERTED.StreamId VALUES (N'preserved-stream', 42);",
            connection
        );
        var streamId = (int)(await seed.ExecuteScalarAsync())!;

        // The first call upgrades the legacy constraint; subsequent calls must leave the covering index intact.
        await RunBaseline(connection, schema);
        await RunBaseline(connection, schema);

        await using var index = new SqlCommand(
            $"""
             SELECT COUNT(*)
             FROM sys.indexes i
             JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
             JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
             WHERE i.object_id = OBJECT_ID('{schema.SchemaName}.Streams')
               AND i.name = N'UQ_StreamName' AND i.is_unique = 1 AND i.is_unique_constraint = 0 AND i.type = 2
               AND ((c.name = N'StreamName' AND ic.key_ordinal = 1)
                 OR (c.name = N'Version' AND ic.is_included_column = 1));
             """,
            connection
        );
        await Assert.That((int)(await index.ExecuteScalarAsync())!).IsEqualTo(2);

        await using var preserved = new SqlCommand(
            $"SELECT [Version] FROM {schema.SchemaName}.Streams WHERE StreamId = @id AND StreamName = N'preserved-stream';",
            connection
        );
        preserved.Parameters.AddWithValue("@id", streamId);
        await Assert.That((int)(await preserved.ExecuteScalarAsync())!).IsEqualTo(42);

        await using var duplicate = new SqlCommand(
            $"INSERT INTO {schema.SchemaName}.Streams (StreamName) VALUES (N'preserved-stream');",
            connection
        );
        var error = await Assert.ThrowsAsync<SqlException>(() => duplicate.ExecuteNonQueryAsync());
        await Assert.That(error!.Number).IsEqualTo(2601);
    }

    /// <summary>
    /// Runs the script without a transaction, as it can happen when the schema is deployed separately.
    /// </summary>
    [Test]
    public async Task ShouldKeepStreamNameUniqueWhenUpgradeFails() {
        var schema = new Schema(fixture.SchemaName);
        await using var connection = new SqlConnection(fixture.Container.GetConnectionString());
        await connection.OpenAsync();

        await Execute(
            $"""
             DROP INDEX UQ_StreamName ON {schema.SchemaName}.Streams;
             ALTER TABLE {schema.SchemaName}.Streams ADD CONSTRAINT UQ_StreamName UNIQUE NONCLUSTERED (StreamName);
             """
        );
        await Execute("CREATE TRIGGER FailCreateIndex ON DATABASE FOR CREATE_INDEX AS THROW 50000, N'Index creation failed', 1;");

        await using var stream = typeof(Schema).Assembly.GetManifestResourceStream(
            typeof(Schema).Assembly.GetManifestResourceNames().Single(x => x.EndsWith("0001_Baseline.sql"))
        );
        using var reader = new StreamReader(stream!);
        var       script = (await reader.ReadToEndAsync()).Replace("__schema__", schema.SchemaName);

        var error = await Assert.ThrowsAsync<SqlException>(() => Execute(script));
        await Assert.That(error!.Message).Contains("Index creation failed");
        await Assert.That(await IsConstraint()).IsTrue();

        await Execute("DROP TRIGGER FailCreateIndex ON DATABASE;");
        await Execute(script);
        await Assert.That(await IsConstraint()).IsFalse();

        // The index is restored if an earlier upgrade removed the constraint and failed to create the index
        await Execute($"DROP INDEX UQ_StreamName ON {schema.SchemaName}.Streams;");
        await Execute(script);
        await Assert.That(await IsConstraint()).IsFalse();

        return;

        async Task Execute(string sql) {
            await using var command = new SqlCommand(sql, connection);
            await command.ExecuteNonQueryAsync();
        }

        // Null when there is no unique index with this name
        async Task<bool?> IsConstraint() {
            await using var command = new SqlCommand(
                $"""
                 SELECT is_unique_constraint FROM sys.indexes
                 WHERE object_id = OBJECT_ID('{schema.SchemaName}.Streams') AND name = N'UQ_StreamName' AND is_unique = 1;
                 """,
                connection
            );

            return (bool?)await command.ExecuteScalarAsync();
        }
    }

    /// <summary>
    /// Creates the schema as if the database had no version, because the baseline only runs once
    /// </summary>
    async Task RunBaseline(SqlConnection connection, Schema schema) {
        await using var command = new SqlCommand($"DROP TABLE {schema.SchemaName}.SchemaVersions;", connection);
        await command.ExecuteNonQueryAsync();
        await schema.CreateSchema(fixture.Container.GetConnectionString(), null, default);
    }
}
