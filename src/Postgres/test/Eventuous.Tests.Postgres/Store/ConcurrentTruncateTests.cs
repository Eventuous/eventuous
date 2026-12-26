// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Npgsql;

namespace Eventuous.Tests.Postgres.Store;

[ClassDataSource<StoreFixture>]
public class ConcurrentTruncateTests {
    static readonly TimeSpan BlockTimeout = TimeSpan.FromSeconds(10);

    readonly StoreFixture _fixture;

    public ConcurrentTruncateTests(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        _fixture = fixture;
    }

    /// <summary>
    /// An open transaction changes the stream version, as an append does. Truncate must wait for it and then check the new version.
    /// </summary>
    [Test]
    [Category("Store")]
    public async Task ShouldCheckVersionAfterConcurrentAppendCompletes(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();
        await _fixture.AppendEvents(stream, [.. _fixture.CreateEvents(3)], ExpectedStreamVersion.NoStream);

        await using var connection = new NpgsqlConnection(_fixture.Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using (var append = new NpgsqlCommand($"update {_fixture.SchemaName}.streams set version = version + 1 where stream_name = @name", connection, transaction)) {
            append.Parameters.AddWithValue("name", stream.ToString());
            await append.ExecuteNonQueryAsync(cancellationToken);
        }

        var truncate = _fixture.EventStore.TruncateStream(stream, new(100), new(2), cancellationToken);
        await WaitUntilBlockedOrCompleted(truncate, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        await Assert.That(() => truncate).Throws<PostgresException>().WithMessageContaining("WrongExpectedVersion");

        var events = await _fixture.EventStore.ReadEvents(stream, StreamReadPosition.Start, 100, true, cancellationToken);
        await Assert.That(events.Length).IsEqualTo(3);
    }

    async Task WaitUntilBlockedOrCompleted(Task truncate, CancellationToken cancellationToken) {
        const string sql = "select count(*) from pg_stat_activity where wait_event_type = 'Lock' and query like @query";

        await using var connection = new NpgsqlConnection(_fixture.Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("query", $"%{_fixture.SchemaName}.truncate_stream%");

        var deadline = DateTime.UtcNow + BlockTimeout;

        while (!truncate.IsCompleted && (long)(await command.ExecuteScalarAsync(cancellationToken))! == 0) {
            if (DateTime.UtcNow > deadline) throw new TimeoutException($"Truncate was not blocked within {BlockTimeout}.");

            await Task.Delay(20, cancellationToken);
        }
    }
}
