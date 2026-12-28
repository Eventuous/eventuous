// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data;
using Eventuous.SqlServer;
using Microsoft.Data.SqlClient;

namespace Eventuous.Tests.SqlServer.Store;

[ClassDataSource<StoreFixture>]
public class TryInsertTombstoneTests(StoreFixture fixture) {
    [Test]
    public async Task ShouldFillGapsConcurrentlyWithoutDisturbingIdentity(CancellationToken cancellationToken) {
        const int gaps = 10;

        await using var connection = await Open(cancellationToken);
        for (var i = 0; i < gaps; i++) await Append(connection, $"burnt-{i}", commit: false);
        var last = await Append(connection, "stream", commit: true);

        await Assert.That(last).IsEqualTo(gaps);

        // Two subscriptions for every gap. One can give up waiting for another, so repeat like the polling loop does.
        for (var round = 0; round < 20 && await Count() < gaps; round++) {
            await Task.WhenAll(Enumerable.Range(0, gaps * 2).Select(i => FillGap(i % gaps)));
        }

        await Assert.That(await Count()).IsEqualTo(gaps);

        var positions = await Scalar<string>(
            connection,
            $"SELECT STRING_AGG(CAST(StreamPosition AS VARCHAR(10)), ',') WITHIN GROUP (ORDER BY StreamPosition) FROM {fixture.SchemaName}.Messages WHERE MessageType = N'$tombstone'"
        );
        await Assert.That(positions).IsEqualTo(string.Join(',', Enumerable.Range(0, gaps)));

        var version = await Scalar<int>(connection, $"SELECT [Version] FROM {fixture.SchemaName}.Streams WHERE StreamName = N'__tombstones__'");
        await Assert.That(version).IsEqualTo(gaps - 1);

        await Assert.That(await Append(connection, "next-stream", commit: true)).IsEqualTo(last + 1);

        return;

        async Task FillGap(long position) {
            await using var own = await Open(cancellationToken);
            await TryInsertTombstone(own, position);
        }

        Task<int> Count() => Scalar<int>(connection, $"SELECT COUNT(*) FROM {fixture.SchemaName}.Messages WHERE MessageType = N'$tombstone'");
    }

    [Test]
    public async Task ShouldNotReplaceCommittedEvent(CancellationToken cancellationToken) {
        await using var connection = await Open(cancellationToken);
        var position = await Append(connection, "stream", commit: true);
        var last     = await Append(connection, "other-stream", commit: true);

        await TryInsertTombstone(connection, position);

        var type = await Scalar<string>(connection, $"SELECT MessageType FROM {fixture.SchemaName}.Messages WHERE GlobalPosition = {position}");
        await Assert.That(type).IsEqualTo("TestEvent");

        // The same session can still append, so IDENTITY_INSERT is off again
        await Assert.That(await Append(connection, "next-stream", commit: true)).IsEqualTo(last + 1);
    }

    /// <summary>
    /// An explicit value above the current identity would move the identity.
    /// </summary>
    [Test]
    public async Task ShouldRejectPositionThatIsNotAllocated(CancellationToken cancellationToken) {
        await using var connection = await Open(cancellationToken);
        var position = await Append(connection, "stream", commit: true);

        // ReSharper disable once AccessToDisposedClosure
        var error = await Assert.That(async () => await TryInsertTombstone(connection, position + 1)).Throws<SqlException>();
        await Assert.That(error!.Message).Contains("not allocated");
        await Assert.That(await Append(connection, "next-stream", commit: true)).IsEqualTo(position + 1);
    }

    /// <summary>
    /// An append gets its identity value just before it locks the row. If a tombstone takes the position in between, the
    /// append must fail as a whole and leave the tombstone in place.
    /// </summary>
    [Test]
    public async Task ShouldFailAppendWhenTombstoneTookItsPosition(CancellationToken cancellationToken) {
        await using var connection = await Open(cancellationToken);
        var gap  = await Append(connection, "burnt", commit: false);
        var last = await Append(connection, "stream", commit: true);
        await TryInsertTombstone(connection, gap);

        // Makes the next append get the position of the tombstone. The identity starts with the reseed value plus one.
        await Scalar<int>(connection, $"DBCC CHECKIDENT (N'{fixture.SchemaName}.Messages', RESEED, {gap - 1}) WITH NO_INFOMSGS; SELECT 1;");

        // ReSharper disable once AccessToDisposedClosure
        var error = await Assert.That(async () => await Append(connection, "late", commit: true)).Throws<SqlException>();
        await Assert.That(error!.Message).Contains("PK_Events");

        var streams = await Scalar<int>(connection, $"SELECT COUNT(*) FROM {fixture.SchemaName}.Streams WHERE StreamName = N'late'");
        await Assert.That(streams).IsEqualTo(0);
        var rows = await Scalar<int>(connection, $"SELECT COUNT(*) FROM {fixture.SchemaName}.Messages WHERE GlobalPosition <= {last}");
        await Assert.That(rows).IsEqualTo(2);
    }

    /// <summary>
    /// The return code tells an append that is still open from a position that is resolved.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldReportWhetherPositionIsResolved(bool commit, CancellationToken cancellationToken) {
        await using var connection = await Open(cancellationToken);
        await using var slow       = await Open(cancellationToken);

        await using var transaction = (SqlTransaction)await slow.BeginTransactionAsync(cancellationToken);
        var position = await Append(slow, "slow", transaction);
        await Append(connection, "stream", commit: true);

        await Assert.That(await TryInsertTombstone(connection, position)).IsEqualTo(Pending);

        if (commit) await transaction.CommitAsync(cancellationToken);
        else await transaction.RollbackAsync(cancellationToken);

        await Assert.That(await TryInsertTombstone(connection, position)).IsEqualTo(Resolved);

        var type = await Scalar<string>(connection, $"SELECT MessageType FROM {fixture.SchemaName}.Messages WHERE GlobalPosition = {position}");
        await Assert.That(type).IsEqualTo(commit ? "TestEvent" : "$tombstone");
    }

    const int Resolved = 0;
    const int Pending  = 1;

    async Task<SqlConnection> Open(CancellationToken cancellationToken) {
        var connection = new SqlConnection(fixture.Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);

        return connection;
    }

    async Task<int> TryInsertTombstone(SqlConnection connection, long position) {
        await using var command = new SqlCommand(new Schema(fixture.SchemaName).TryInsertTombstone, connection);
        command.CommandType = CommandType.StoredProcedure;
        command.Parameters.AddWithValue("@gap_position", position);
        command.Parameters.AddWithValue("@stream_name", "__tombstones__");
        command.Parameters.AddWithValue("@message_type", "$tombstone");
        command.Parameters.AddWithValue("@message_id", Guid.NewGuid());
        var result = command.Parameters.Add("@result", SqlDbType.Int);
        result.Direction = ParameterDirection.ReturnValue;
        await command.ExecuteNonQueryAsync();

        return (int)result.Value;
    }

    /// <summary>
    /// Appends one event to a new stream and returns its global position, which stays empty when the append is rolled back.
    /// </summary>
    async Task<long> Append(SqlConnection connection, string stream, bool commit) {
        await using var transaction = (SqlTransaction)await connection.BeginTransactionAsync();

        var position = await Append(connection, stream, transaction);

        if (commit) await transaction.CommitAsync();
        else await transaction.RollbackAsync();

        return position;
    }

    async Task<long> Append(SqlConnection connection, string stream, SqlTransaction transaction) {
        await using var command = new SqlCommand(
            $"""
             DECLARE @messages {fixture.SchemaName}.StreamMessage;
             INSERT INTO @messages VALUES (NEWID(), N'TestEvent', @json, @json);
             EXEC {fixture.SchemaName}.append_events @stream, -1, NULL, @messages;
             """,
            connection,
            transaction
        );
        command.Parameters.AddWithValue("@json", "{}");
        command.Parameters.AddWithValue("@stream", stream);

        await using var reader = await command.ExecuteReaderAsync();
        await reader.ReadAsync();

        return reader.GetInt64(1);
    }

    static async Task<T> Scalar<T>(SqlConnection connection, string sql) {
        await using var command = new SqlCommand(sql, connection);

        return (T)(await command.ExecuteScalarAsync())!;
    }
}
