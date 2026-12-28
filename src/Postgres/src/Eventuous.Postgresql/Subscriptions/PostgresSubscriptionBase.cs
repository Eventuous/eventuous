// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sql.Base.Subscriptions;
using Eventuous.Sql.Base;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Filters;
using Microsoft.Extensions.Logging;

namespace Eventuous.Postgresql.Subscriptions;

public abstract class PostgresSubscriptionBase<T>(
        NpgsqlDataSource      dataSource,
        T                     options,
        ICheckpointStore      checkpointStore,
        ConsumePipe           consumePipe,
        SubscriptionKind      kind,
        ILoggerFactory?       loggerFactory,
        IEventSerializer?     eventSerializer,
        IMetadataSerializer?  metaSerializer,
        PostgresStoreOptions? storeOptions
    )
    : SqlSubscriptionBase<T, NpgsqlConnection>(
        options,
        checkpointStore,
        consumePipe,
        options.ConcurrencyLimit,
        kind,
        loggerFactory,
        eventSerializer,
        metaSerializer
    )
    where T : PostgresSubscriptionBaseOptions {
    protected Schema Schema { get; } = new(
        storeOptions?.Schema is not null and not Schema.DefaultSchema
            ? storeOptions.Schema
            : options.Schema
    );

    protected NpgsqlDataSource DataSource { get; } = dataSource;

    // The concrete type also isolates custom subscriptions that change the end-of-stream query.
    protected object GetEndOfStreamSourceKey(string? streamName)
        => CreateEndOfStreamSourceKey(GetType(), PostgresSourceIdentity.Get(DataSource), Schema.Name, streamName);

    protected override async ValueTask<NpgsqlConnection> OpenConnection(CancellationToken cancellationToken)
        => await DataSource.OpenConnectionAsync(cancellationToken).NoContext();

    protected override bool IsTransient(Exception exception) => exception is PostgresException { IsTransient: true };

    /// <inheritdoc />
    /// <remarks>
    /// Inserts a tombstone at the gap position. The insert waits for an append that is still open at that position until
    /// lock_timeout, statement_timeout or the command timeout expires.
    /// </remarks>
    protected override async ValueTask<GapHandlingResult> HandleGapTimeout(long gapPosition, long currentStart, CancellationToken cancellationToken) {
        try {
            await using var connection = await DataSource.OpenConnectionAsync(cancellationToken).NoContext();
            await using var cmd        = new NpgsqlCommand(Schema.TryInsertTombstone, connection);
            cmd.Parameters.AddWithValue("@_gap_position", gapPosition);
            cmd.Parameters.AddWithValue("@_stream_name", PostgresSubscriptionConstants.TombstoneStream);
            cmd.Parameters.AddWithValue("@_type", PostgresSubscriptionConstants.TombstoneMessageType);
            cmd.Parameters.AddWithValue("@_id", Guid.NewGuid());

            try {
                await cmd.ExecuteNonQueryAsync(cancellationToken).NoContext();
            } catch (NpgsqlException e) when (IsTimeout(e)) {
                return GapHandlingResult.Pending;
            }

            return GapHandlingResult.Resolved;
        } catch (Exception e) when (!cancellationToken.IsCancellationRequested) {
            Log.WarnLog?.Log(e, "Failed to insert a tombstone at global position {Position}", gapPosition);

            return GapHandlingResult.Failed;
        }

        // Npgsql reports the command timeout with an inner TimeoutException
        static bool IsTimeout(NpgsqlException exception)
            => exception is PostgresException { SqlState: PostgresErrorCodes.LockNotAvailable or PostgresErrorCodes.QueryCanceled }
                or { InnerException: TimeoutException };
    }

    protected override bool ShouldSkipEvent(PersistedEvent evt)
        => evt is { StreamName: PostgresSubscriptionConstants.TombstoneStream, MessageType: PostgresSubscriptionConstants.TombstoneMessageType };
}

public static class PostgresSubscriptionConstants {
    public const string TombstoneStream    = "__tombstones__";
    public const string TombstoneMessageType = "$tombstone";
}

public abstract record PostgresSubscriptionBaseOptions : SqlSubscriptionOptionsBase {
    protected PostgresSubscriptionBaseOptions() {
        Schema = Postgresql.Schema.DefaultSchema;
    }
}
