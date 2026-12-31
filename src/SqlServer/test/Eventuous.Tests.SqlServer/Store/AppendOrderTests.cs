// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data;
using Eventuous.SqlServer;
using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Microsoft.Data.SqlClient;

namespace Eventuous.Tests.SqlServer.Store;

[ClassDataSource<StoreFixture>]
public class AppendOrderTests {
    const int BatchSize = 200;

    readonly StoreFixture _fixture;
    readonly Schema       _schema;

    public AppendOrderTests(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        _fixture = fixture;
        _schema  = new(fixture.SchemaName);
    }

    [Test]
    public async Task ShouldKeepBatchOrder() {
        var stream = Helpers.GetStreamName();
        var first  = CreateBatch();
        var second = CreateBatch();

        await _fixture.EventStore.AppendEvents(stream, ExpectedStreamVersion.NoStream, first, default);
        var result = await _fixture.EventStore.AppendEvents(stream, new(BatchSize - 1), second, default);

        await using var connection = await Open();
        var stored = await ReadByGlobalPosition(connection, stream);

        await Assert.That(stored.Select(x => x.MessageId).SequenceEqual([.. first.Select(x => x.Id), .. second.Select(x => x.Id)])).IsTrue();
        await Assert.That(stored.Select(x => x.StreamPosition).SequenceEqual(Enumerable.Range(0, BatchSize * 2))).IsTrue();
        await Assert.That((long)result.GlobalPosition).IsEqualTo(stored[^1].GlobalPosition);
    }

    [Test]
    public async Task ShouldOrderByOrdinalWhenRowsAreOutOfOrder() {
        await using var connection = await Open();

        var ids  = Enumerable.Range(0, BatchSize).Select(_ => Guid.NewGuid()).ToArray();
        var rows = CreateTable(withOrdinal: true);

        // Gaps between the ordinals are fine, only their order matters
        foreach (var i in Enumerable.Range(0, BatchSize).Reverse()) rows.Rows.Add(i * 3 + 7, ids[i], "TestEvent", "{}", "{}");

        var position = await Append(connection, _schema.AppendOrderedEvents, "out-of-order", rows);

        var stored = await ReadByGlobalPosition(connection, "out-of-order");
        await Assert.That(stored.Select(x => x.MessageId).SequenceEqual(ids)).IsTrue();
        await Assert.That(stored.Select(x => x.StreamPosition).SequenceEqual(Enumerable.Range(0, BatchSize))).IsTrue();
        await Assert.That(position).IsEqualTo(stored[^1].GlobalPosition);
    }

    /// <summary>
    /// Instances of the previous version call append_events with the type that has no ordinal, for example, during a rolling
    /// deployment.
    /// </summary>
    [Test]
    public async Task ShouldAcceptAppendsFromPreviousVersion() {
        await using var connection = await Open();

        var ids  = Enumerable.Range(0, 3).Select(_ => Guid.NewGuid()).ToArray();
        var rows = CreateTable(withOrdinal: false);
        foreach (var id in ids) rows.Rows.Add(id, "TestEvent", "{}", "{}");

        var position = await Append(connection, _schema.AppendEvents, "previous-version", rows);

        var stored = await ReadByGlobalPosition(connection, "previous-version");
        await Assert.That(stored.Select(x => x.MessageId)).IsEquivalentTo(ids);
        await Assert.That(stored.Select(x => x.StreamPosition).SequenceEqual([0, 1, 2])).IsTrue();
        await Assert.That(position).IsEqualTo(stored[^1].GlobalPosition);
    }

    [Test]
    public async Task ShouldUpgradeDatabaseAndKeepPermissions() {
        await using var connection = await Open();
        await DowngradeSchema(connection);

        await Execute(
            connection,
            $"""
             CREATE USER [app]]user] WITHOUT LOGIN;
             CREATE USER denied_user WITHOUT LOGIN;
             GRANT EXECUTE ON {_schema.AppendEvents} TO [app]]user];
             GRANT EXECUTE ON TYPE::{_schema.SchemaName}.StreamMessage TO [app]]user] WITH GRANT OPTION;
             DENY EXECUTE ON {_schema.AppendEvents} TO denied_user;
             """
        );

        // The schema scripts must run before the new version can append. Until then, appends fail and store nothing.
        var stream = Helpers.GetStreamName();
        var batch  = CreateBatch();
        var error  = await Assert.That(async () => await _fixture.EventStore.AppendEvents(stream, ExpectedStreamVersion.NoStream, batch, default)).Throws<Exception>();
        await Assert.That(error!.GetBaseException().Message).Contains("append_ordered_events");

        await CreateSchema();

        string[] upgraded = [
            "append_events app]user GRANT",
            "append_events denied_user DENY",
            "append_ordered_events app]user GRANT",
            "append_ordered_events denied_user DENY",
            "OrderedStreamMessage app]user GRANT_WITH_GRANT_OPTION",
            "StreamMessage app]user GRANT_WITH_GRANT_OPTION"
        ];
        await Assert.That(await ReadPermissions(connection)).IsEquivalentTo(upgraded);

        await _fixture.EventStore.AppendEvents(stream, ExpectedStreamVersion.NoStream, batch, default);
        var stored = await ReadByGlobalPosition(connection, stream);
        await Assert.That(stored.Select(x => x.MessageId).SequenceEqual(batch.Select(x => x.Id))).IsTrue();

        // Running the scripts again must not bring back a permission that was revoked after the upgrade
        await Execute(connection, $"REVOKE EXECUTE ON {_schema.AppendOrderedEvents} FROM [app]]user];");
        // Without a version, the baseline runs again
        await Execute(connection, $"DROP TABLE {_schema.SchemaName}.SchemaVersions;");
        await CreateSchema();
        await Assert.That(await ReadPermissions(connection)).IsEquivalentTo(upgraded.Where(x => x != "append_ordered_events app]user GRANT"));

        await _fixture.EventStore.AppendEvents(stream, new(BatchSize - 1), CreateBatch(), default);
        await Assert.That((await ReadByGlobalPosition(connection, stream)).Count).IsEqualTo(BatchSize * 2);
    }

    /// <summary>
    /// SQL Server hides the permissions of other users from db_ddladmin, so the upgrade can't copy them.
    /// </summary>
    [Test]
    public async Task ShouldNotUpgradeWhenPermissionsAreHidden() {
        await using var connection = await Open();
        await DowngradeSchema(connection);
        await Execute(connection, "CREATE USER deployer WITHOUT LOGIN; ALTER ROLE db_ddladmin ADD MEMBER deployer;");

        var script = await ReadSchemaScript();

        await Execute(connection, "EXECUTE AS USER = 'deployer';");
        // ReSharper disable once AccessToDisposedClosure
        var error = await Assert.That(async () => await Execute(connection, script)).Throws<SqlException>();
        await Execute(connection, "REVERT;");
        await Assert.That(error!.Message).Contains("Run the Eventuous schema scripts once as a member of db_owner");

        await using var command = new SqlCommand(
            $"SELECT COUNT(*) WHERE TYPE_ID('{_schema.SchemaName}.OrderedStreamMessage') IS NULL AND OBJECT_ID('{_schema.AppendOrderedEvents}') IS NULL;",
            connection
        );
        await Assert.That((int)(await command.ExecuteScalarAsync())!).IsEqualTo(1);
    }

    /// <summary>
    /// SQL Server ignores a GRANT to the current user without an error.
    /// </summary>
    [Test]
    public async Task ShouldKeepPermissionsOfUserThatRunsUpgrade() {
        await using var connection = await Open();
        await DowngradeSchema(connection);

        await Execute(
            connection,
            $"""
             CREATE USER deployer WITHOUT LOGIN;
             ALTER ROLE db_owner ADD MEMBER deployer;
             GRANT EXECUTE ON {_schema.AppendEvents} TO deployer;
             GRANT EXECUTE ON TYPE::{_schema.SchemaName}.StreamMessage TO deployer;
             """
        );

        await Execute(connection, "EXECUTE AS USER = 'deployer';");
        await Execute(connection, await ReadSchemaScript());
        await Execute(connection, "REVERT;");

        await Assert.That(await ReadPermissions(connection)).IsEquivalentTo([
            "append_events deployer GRANT",
            "append_ordered_events deployer GRANT",
            "OrderedStreamMessage deployer GRANT",
            "StreamMessage deployer GRANT"
        ]);
    }

    async Task<string> ReadSchemaScript() {
        await using var stream = typeof(Schema).Assembly.GetManifestResourceStream(
            typeof(Schema).Assembly.GetManifestResourceNames().Single(x => x.EndsWith("0001_Baseline.sql"))
        );
        using var reader = new StreamReader(stream!);

        return (await reader.ReadToEndAsync()).Replace("__schema__", _schema.SchemaName);
    }

    static NewStreamEvent[] CreateBatch()
        => [.. Enumerable.Range(0, BatchSize).Select(_ => new NewStreamEvent(Guid.NewGuid(), Helpers.CreateEvent(), new()))];

    Task CreateSchema() => _schema.CreateSchema(_fixture.Container.GetConnectionString(), null, default);

    async Task<SqlConnection> Open() {
        var connection = new SqlConnection(_fixture.Container.GetConnectionString());
        await connection.OpenAsync();

        return connection;
    }

    /// <summary>
    /// Removes the new objects and brings back append_events that uses StreamMessage directly. Only its signature matters.
    /// </summary>
    async Task DowngradeSchema(SqlConnection connection) {
        await Execute(
            connection,
            $"""
             DROP PROCEDURE {_schema.AppendEvents};
             DROP PROCEDURE {_schema.AppendOrderedEvents};
             DROP TYPE {_schema.SchemaName}.OrderedStreamMessage;
             DROP TABLE {_schema.SchemaName}.SchemaVersions;
             """
        );

        await Execute(
            connection,
            $"""
             CREATE PROCEDURE {_schema.AppendEvents}
                 @stream_name NVARCHAR(850),
                 @expected_version INT,
                 @created DATETIME2(7) NULL,
                 @messages {_schema.SchemaName}.StreamMessage READONLY
             AS SELECT COUNT(*) FROM @messages;
             """
        );
    }

    static async Task Execute(SqlConnection connection, string sql) {
        await using var command = new SqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    static DataTable CreateTable(bool withOrdinal) {
        var table = new DataTable();
        if (withOrdinal) table.Columns.Add("ordinal", typeof(int));
        table.Columns.Add("message_id", typeof(Guid));
        table.Columns.Add("message_type", typeof(string));
        table.Columns.Add("json_data", typeof(string));
        table.Columns.Add("json_metadata", typeof(string));

        return table;
    }

    static async Task<long> Append(SqlConnection connection, string procedure, string stream, DataTable rows) {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();
        await using var command     = new SqlCommand(procedure, connection, transaction);
        command.CommandType = CommandType.StoredProcedure;
        command.Parameters.AddWithValue("@stream_name", stream);
        command.Parameters.AddWithValue("@expected_version", -1);
        command.Parameters.AddWithValue("@created", DateTime.UtcNow);
        command.Parameters.Add("@messages", SqlDbType.Structured).Value = rows;

        long position;

        await using (var reader = await command.ExecuteReaderAsync()) {
            await reader.ReadAsync();
            position = reader.GetInt64(1);
        }

        await transaction.CommitAsync();

        return position;
    }

    async Task<List<(Guid MessageId, int StreamPosition, long GlobalPosition)>> ReadByGlobalPosition(SqlConnection connection, string stream) {
        await using var command = new SqlCommand(
            $"""
             SELECT m.MessageId, m.StreamPosition, m.GlobalPosition
             FROM {_schema.SchemaName}.Messages m
             JOIN {_schema.SchemaName}.Streams s ON s.StreamId = m.StreamId
             WHERE s.StreamName = @stream
             ORDER BY m.GlobalPosition;
             """,
            connection
        );
        command.Parameters.AddWithValue("@stream", stream);

        var result = new List<(Guid, int, long)>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add((reader.GetGuid(0), reader.GetInt32(1), reader.GetInt64(2)));

        return result;
    }

    async Task<List<string>> ReadPermissions(SqlConnection connection) {
        await using var command = new SqlCommand(
            $"""
             SELECT CONCAT(o.name, ' ', USER_NAME(p.grantee_principal_id), ' ', p.state_desc COLLATE DATABASE_DEFAULT)
             FROM sys.database_permissions p
             JOIN (
                 SELECT 1 AS class, object_id AS id, name FROM sys.procedures WHERE schema_id = SCHEMA_ID('{_schema.SchemaName}')
                 UNION ALL
                 SELECT 6, user_type_id, name FROM sys.table_types WHERE schema_id = SCHEMA_ID('{_schema.SchemaName}')
             ) o ON o.class = p.class AND o.id = p.major_id;
             """,
            connection
        );

        var result = new List<string>();
        await using var reader = await command.ExecuteReaderAsync();
        while (await reader.ReadAsync()) result.Add(reader.GetString(0));

        return result;
    }
}
