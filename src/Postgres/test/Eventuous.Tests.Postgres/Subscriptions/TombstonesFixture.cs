// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Postgresql;
using Eventuous.Postgresql.Extensions;
using Eventuous.Postgresql.Subscriptions;
using Eventuous.Sql.Base;
using Eventuous.Sql.Base.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace Eventuous.Tests.Postgres.Subscriptions;

public class TombstonesFixture(
        Action<PostgresAllStreamSubscriptionOptions> configureOptions,
        string?                                      connectionSettings = null
    )
    : SubscriptionFixture<PostgresStore, RecordingAllStreamSubscription, PostgresAllStreamSubscriptionOptions, TestEventHandler>(configureOptions, false) {
    protected internal new TestEventHandler Handler => base.Handler;
    protected internal new ValueTask StartSubscription() => base.StartSubscription();
    protected internal new ValueTask StopSubscription() => base.StopSubscription();

    protected override string GetConnectionString() => $"{base.GetConnectionString()};{connectionSettings}";

    protected override void GetDependencies(IServiceProvider provider) {
        base.GetDependencies(provider);
        TypeMapper.RegisterKnownEventTypes(typeof(TestEvent).Assembly);
        _subscription = (RecordingAllStreamSubscription)provider.GetRequiredService<IMessageSubscription>();
    }

    RecordingAllStreamSubscription _subscription = null!;

    public IReadOnlyCollection<GapHandlingAttempt> GapHandlingAttempts => _subscription.Attempts;

    /// <summary>
    /// Waits until the subscription tried to fill the position twice, and found both times that the append might still
    /// be open. Returns how many such attempts there were when the timeout expires.
    /// </summary>
    public async Task<int> WaitForTwoPendingAttempts(long position, CancellationToken cancellationToken) {
        var deadline = DateTime.UtcNow.AddSeconds(20);

        while (CountPending() < 2 && DateTime.UtcNow < deadline) {
            await Task.Delay(50, cancellationToken);
        }

        return CountPending();

        int CountPending() => _subscription.Attempts.Count(x => x == new GapHandlingAttempt(position, GapHandlingResult.Pending));
    }

    public Task AppendTestEvent(StreamName stream)
        => EventStore.AppendEvents(stream, ExpectedStreamVersion.NoStream, [new(Guid.NewGuid(), TestEvent.Create(), new())], CancellationToken.None);

    /// <summary>
    /// Appends one event to a new stream and returns the transaction, which is still open.
    /// </summary>
    public async Task<NpgsqlTransaction> AppendWithoutCommit(NpgsqlConnection connection, StreamName stream, object evt, CancellationToken cancellationToken) {
        var serialized  = Serializer.SerializeEvent(evt);
        var transaction = await connection.BeginTransactionAsync(cancellationToken);

        await using var command = new NpgsqlCommand(
            $"""
             select * from {SchemaName}.append_events(
                 @stream, -1, (now() at time zone 'utc'), array[row(@id, @type, @data::jsonb, '{"{}"}'::jsonb)::{SchemaName}.stream_message]
             )
             """,
            connection,
            transaction
        );
        command.Parameters.AddWithValue("stream", stream.ToString());
        command.Parameters.AddWithValue("id", Guid.NewGuid());
        command.Parameters.AddWithValue("type", serialized.EventType);
        command.Parameters.AddWithValue("data", System.Text.Encoding.UTF8.GetString(serialized.Payload));
        await command.ExecuteNonQueryAsync(cancellationToken);

        return transaction;
    }

    public async Task Execute(string sql) {
        await using var command = DataSource.CreateCommand(sql);
        await command.ExecuteNonQueryAsync();
    }

    /// <summary>
    /// Two events, then global positions burnt by rolled back appends (one by default), then three more events. The burnt
    /// positions are never filled, so only gap handling decides whether the last three are ever seen.
    /// </summary>
    public async Task ArrangePermanentGap(StreamName streamName, int positions = 1) {
        await this.AppendEvents(streamName, [.. this.CreateEvents(2)], ExpectedStreamVersion.NoStream);

        for (var i = 0; i < positions; i++) {
            await InsertGap(streamName, 1);
        }

        await this.AppendEvents(streamName, [.. this.CreateEvents(3)], ExpectedStreamVersion.Any);
    }

    /// <summary>
    /// Polls the handled messages until <paramref name="count"/> arrive or the timeout expires, and returns
    /// how many actually arrived so the caller can assert on it.
    /// </summary>
    public async Task<int> WaitForHandled(int count, TimeSpan timeout, CancellationToken cancellationToken) {
        var deadline = DateTime.UtcNow + timeout;

        while (Handler.Handled.Count < count && DateTime.UtcNow < deadline) {
            await Task.Delay(50, cancellationToken);
        }

        return Handler.Handled.Count;
    }

    public async Task InsertGap(StreamName streamName, int expectedVersion) {
        await using var conn = await DataSource.OpenConnectionAsync();
        await using var tx   = await conn.BeginTransactionAsync();

        var appendCmd = conn.GetCommand($"select * from {SchemaName}.append_events(@_stream_name, @_expected_version, @_created, @_messages, @_enable_delay)", tx)
            .Add("_stream_name", NpgsqlTypes.NpgsqlDbType.Varchar, streamName.ToString())
            .Add("_expected_version", NpgsqlTypes.NpgsqlDbType.Integer, expectedVersion)
            .Add("_created", DateTime.UtcNow)
            .Add("_messages", new[] { new NewPersistedEvent(Guid.NewGuid(), "GapTemp", "{}", null) })
            .Add("_enable_delay", false);
        await appendCmd.ExecuteNonQueryAsync();
        await tx.RollbackAsync(); // leaves a gap in global_position sequence
    }

    public async Task<long> CountTombstones() {
        await using var conn = await DataSource.OpenConnectionAsync();

        var cmd = conn.GetCommand($"select count(1) from {SchemaName}.messages where message_type = @_message_type")
            .Add("_message_type", PostgresSubscriptionConstants.TombstoneMessageType);
        var result = await cmd.ExecuteScalarAsync();

        return result is DBNull ? 0 : (long)result!;
    }
}
