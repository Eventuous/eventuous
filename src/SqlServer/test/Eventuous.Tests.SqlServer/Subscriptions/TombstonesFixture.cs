// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sql.Base.Subscriptions;
using Eventuous.SqlServer.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Eventuous.Tests.SqlServer.Subscriptions;

public class TombstonesFixture(
        Action<SqlServerAllStreamSubscriptionOptions> configureOptions,
        string?                                       connectionSettings    = null,
        bool                                          readCommittedSnapshot = false
    )
    : SnapshotSubscriptionFixture(configureOptions, readCommittedSnapshot) {
    protected override string GetConnectionString() => $"{base.GetConnectionString()};{connectionSettings}";

    protected override void GetDependencies(IServiceProvider provider) {
        base.GetDependencies(provider);
        TypeMapper.RegisterKnownEventTypes(typeof(TestEvent).Assembly);

        // A type that the serializer doesn't know never gets to the handler, so tombstones would seem to be skipped
        TypeMapper.AddType<Tombstone>("$tombstone");

        _subscription = (RecordingAllStreamSubscription)provider.GetRequiredService<IMessageSubscription>();
    }

    RecordingAllStreamSubscription _subscription = null!;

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

    /// <summary>
    /// Appends an event, then fails to append another one with the same message id. The failed append breaks a unique
    /// constraint after it gets an identity value, so its global position is never filled.
    /// </summary>
    public async Task AppendThenBurnPosition(StreamName stream) {
        var messageId = Guid.NewGuid();
        await Append(ExpectedStreamVersion.NoStream);

        var error = await Assert.That(async () => await Append(new(0))).Throws<Exception>();
        await Assert.That(error!.ToString()).Contains("UQ_StreamIdAndMessageId");

        return;

        Task Append(ExpectedStreamVersion version)
            => EventStore.AppendEvents(stream, version, [new(messageId, TestEvent.Create(), new())], CancellationToken.None);
    }

    public Task AppendTestEvent(StreamName stream)
        => EventStore.AppendEvents(stream, ExpectedStreamVersion.NoStream, [new(Guid.NewGuid(), TestEvent.Create(), new())], CancellationToken.None);

    /// <summary>
    /// Polls the handled messages until <paramref name="count"/> arrive or the timeout expires, and returns
    /// how many actually arrived so the caller can assert on it.
    /// </summary>
    public async Task<int> WaitForHandled(int count, CancellationToken cancellationToken) {
        var deadline = DateTime.UtcNow.AddSeconds(20);

        while (Handler.Handled.Count < count && DateTime.UtcNow < deadline) {
            await Task.Delay(50, cancellationToken);
        }

        return Handler.Handled.Count;
    }

    public Task<int> CountTombstones()
        => ExecuteScalar<int>(
            $"""
             SELECT COUNT(*)
             FROM {SchemaName}.Messages m
             JOIN {SchemaName}.Streams s ON s.StreamId = m.StreamId
             WHERE m.MessageType = N'$tombstone' AND s.StreamName = N'__tombstones__'
             """
        );

    public async Task<T> ExecuteScalar<T>(string sql) {
        await using var connection = new SqlConnection(ConnectionString);
        await connection.OpenAsync();
        await using var command = new SqlCommand(sql, connection);

        return (T)(await command.ExecuteScalarAsync())!;
    }

    // ReSharper disable once ClassNeverInstantiated.Local
    record Tombstone;
}
