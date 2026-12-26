// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Microsoft.Data.SqlClient;

namespace Eventuous.Tests.SqlServer.Store;

[ClassDataSource<StoreFixture>]
public class ConcurrentTruncateTests {
    const int LockRequestTimeout = 1222;

    static readonly TimeSpan BlockTimeout = TimeSpan.FromSeconds(10);

    readonly StoreFixture _fixture;

    public ConcurrentTruncateTests(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        _fixture = fixture;
    }

    /// <summary>
    /// Another connection locks Messages, which stops truncate after the version check and before the delete. An append must
    /// not be able to lock the stream at that point, because truncate would then delete the events it adds.
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldKeepStreamLockedBetweenVersionCheckAndDelete(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();
        await _fixture.AppendEvents(stream, [.. _fixture.CreateEvents(3)], ExpectedStreamVersion.NoStream);

        await using var gate = new SqlConnection(_fixture.Container.GetConnectionString());
        await gate.OpenAsync(cancellationToken);
        await using var gateTransaction = (SqlTransaction)await gate.BeginTransactionAsync(cancellationToken);

        await using (var hold = new SqlCommand($"SELECT COUNT(*) FROM {_fixture.SchemaName}.Messages WITH (TABLOCKX);", gate, gateTransaction)) {
            await hold.ExecuteNonQueryAsync(cancellationToken);
        }

        var  truncate = _fixture.EventStore.TruncateStream(stream, new(100), new(2), cancellationToken);
        bool locked;

        try {
            await WaitUntilTruncateIsBlocked(cancellationToken);
            locked = await StreamIsLocked(stream, cancellationToken);
        } finally {
            // Lets truncate finish, so that it doesn't outlive the test
            await gateTransaction.RollbackAsync(CancellationToken.None);
        }

        await truncate;

        await Assert.That(locked).IsTrue();
        await Assert.That(await _fixture.EventStore.ReadEvents(stream, StreamReadPosition.Start, 100, true, cancellationToken)).IsEmpty();
    }

    /// <summary>
    /// Takes the same lock as check_stream does for an append, but fails instead of waiting for it
    /// </summary>
    async Task<bool> StreamIsLocked(StreamName stream, CancellationToken cancellationToken) {
        await using var connection = new SqlConnection(_fixture.Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand($"SELECT [Version] FROM {_fixture.SchemaName}.Streams WITH (UPDLOCK, NOWAIT) WHERE StreamName = @stream_name;", connection);
        command.Parameters.AddWithValue("@stream_name", stream.ToString());

        try {
            await command.ExecuteScalarAsync(cancellationToken);

            return false;
        } catch (SqlException e) when (e.Number == LockRequestTimeout) {
            return true;
        }
    }

    async Task WaitUntilTruncateIsBlocked(CancellationToken cancellationToken) {
        var sql = $"""
                   SELECT COUNT(*)
                   FROM sys.dm_exec_requests AS r
                   CROSS APPLY sys.dm_exec_input_buffer(r.session_id, r.request_id) AS b
                   WHERE r.blocking_session_id <> 0
                     AND b.event_info LIKE N'%{_fixture.SchemaName}.truncate_stream%';
                   """;

        await using var connection = new SqlConnection(_fixture.Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new SqlCommand(sql, connection);

        var deadline = DateTime.UtcNow + BlockTimeout;

        while ((int)(await command.ExecuteScalarAsync(cancellationToken))! == 0) {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Truncate was not blocked within {BlockTimeout}.");

            await Task.Delay(20, cancellationToken);
        }
    }
}
