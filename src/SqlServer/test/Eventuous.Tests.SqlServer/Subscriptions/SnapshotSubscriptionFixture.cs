// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Data;
using System.Data.Common;
using Eventuous.Sql.Base;
using Eventuous.SqlServer;
using Eventuous.SqlServer.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.DependencyInjection;

namespace Eventuous.Tests.SqlServer.Subscriptions;

/// <summary>
/// Uses a database with READ_COMMITTED_SNAPSHOT on, which is the default in Azure SQL. Readers then don't wait for
/// uncommitted rows but read past them, so a subscription can see a higher global position before a lower one.
/// The option can't be set for the master database, which the container uses by default.
/// Appends made through the event store wait for a random time between inserting events and committing them.
/// </summary>
/// <param name="configureOptions">Additional subscription options</param>
/// <param name="readCommittedSnapshot">Set to false to get the default isolation of SQL Server outside of Azure</param>
public class SnapshotSubscriptionFixture(
        Action<SqlServerAllStreamSubscriptionOptions>? configureOptions      = null,
        bool                                           readCommittedSnapshot = true
    )
    : SubscriptionFixture<RecordingAllStreamSubscription, SqlServerAllStreamSubscriptionOptions, TestEventHandler>(
        options => {
            ConfigureOptions(options);
            configureOptions?.Invoke(options);
        },
        false
    ) {
    const string DatabaseName = "snapshot_reads";

    protected internal new TestEventHandler Handler => base.Handler;
    protected internal new ValueTask StartSubscription() => base.StartSubscription();
    protected internal new ValueTask StopSubscription() => base.StopSubscription();

    protected override string GetConnectionString()
        => new SqlConnectionStringBuilder(base.GetConnectionString()) { InitialCatalog = DatabaseName }.ConnectionString;

    protected override void SetupServices(IServiceCollection services) {
        CreateDatabase();
        base.SetupServices(services);
    }

    protected override void GetDependencies(IServiceProvider provider) {
        base.GetDependencies(provider);
        EventStore = new DelayedSqlServerStore(new() { ConnectionString = GetConnectionString(), Schema = SchemaName }, Serializer);
    }

    void CreateDatabase() {
        using var connection = new SqlConnection(base.GetConnectionString());
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = $"CREATE DATABASE {DatabaseName}; ALTER DATABASE {DatabaseName} SET READ_COMMITTED_SNAPSHOT {(readCommittedSnapshot ? "ON" : "OFF")};";
        command.ExecuteNonQuery();
    }

    /// <summary>
    /// Appends one event to a new stream and returns the transaction, which is still open.
    /// </summary>
    public async Task<SqlTransaction> AppendWithoutCommit(SqlConnection connection, StreamName stream, object evt, CancellationToken cancellationToken) {
        var serialized  = Serializer.SerializeEvent(evt);
        var transaction = (SqlTransaction)await connection.BeginTransactionAsync(cancellationToken);

        await using var command = connection.CreateCommand();
        command.Transaction = transaction;

        command.CommandText = $"""
                               DECLARE @messages {SchemaName}.StreamMessage;
                               INSERT INTO @messages VALUES (NEWID(), @type, @data, N'{"{}"}');
                               EXEC {SchemaName}.append_events @stream, -1, NULL, @messages;
                               """;
        command.Parameters.AddWithValue("@type", serialized.EventType);
        command.Parameters.AddWithValue("@data", System.Text.Encoding.UTF8.GetString(serialized.Payload));
        command.Parameters.AddWithValue("@stream", stream.ToString());
        await command.ExecuteNonQueryAsync(cancellationToken);

        return transaction;
    }

    static void ConfigureOptions(SqlServerAllStreamSubscriptionOptions options) {
        options.Polling.MinIntervalMs = 0;
        options.Polling.MaxIntervalMs = 0;
    }

    class DelayedSqlServerStore(SqlServerStoreOptions options, IEventSerializer serializer) : SqlServerStore(options, serializer) {
        protected override DbCommand GetAppendCommand(
                SqlConnection         connection,
                SqlTransaction        transaction,
                StreamName            stream,
                ExpectedStreamVersion expectedVersion,
                NewPersistedEvent[]   events
            ) {
            var command = (SqlCommand)base.GetAppendCommand(connection, transaction, stream, expectedVersion, events);

            // The result is returned after the delay, so the store can't commit before it
            command.CommandType = CommandType.Text;

            command.CommandText = $"""
                                   DECLARE @result TABLE (version INT, position BIGINT);
                                   INSERT INTO @result EXEC {Schema.AppendOrderedEvents} @stream_name, @expected_version, @created, @messages;
                                   WAITFOR DELAY @delay;
                                   SELECT version, position FROM @result;
                                   """;
            command.Parameters["@messages"].TypeName = $"{Schema.SchemaName}.OrderedStreamMessage";
            command.Parameters.AddWithValue("@delay", $"00:00:00.{Random.Shared.Next(100):000}");

            return command;
        }
    }
}
