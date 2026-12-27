// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sql.Base;
using Eventuous.Sql.Base.Subscriptions;
using Eventuous.SqlServer.Projections;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Filters;
using Microsoft.Extensions.Logging;

namespace Eventuous.SqlServer.Subscriptions;

using Extensions;

public abstract class SqlServerSubscriptionBase<T> : SqlSubscriptionBase<T, SqlConnection> where T : SqlServerSubscriptionBaseOptions {
    protected Schema Schema { get; }
    readonly  string _connectionString;

    protected SqlServerSubscriptionBase(
            T                           options,
            ICheckpointStore            checkpointStore,
            ConsumePipe                 consumePipe,
            SubscriptionKind            kind,
            ILoggerFactory?             loggerFactory,
            IEventSerializer?           eventSerializer,
            IMetadataSerializer?        metaSerializer,
            SqlServerConnectionOptions? connectionOptions
        ) : base(options, checkpointStore, consumePipe, options.ConcurrencyLimit, kind, loggerFactory, eventSerializer, metaSerializer) {
        Schema = new(
            connectionOptions?.Schema is not null and not Schema.DefaultSchema
                ? connectionOptions.Schema
                : options.Schema
        );
        var connectionString = connectionOptions?.ConnectionString ?? options.ConnectionString;
        _connectionString = Ensure.NotEmptyString(connectionString);
    }

    // The concrete type also isolates custom subscriptions that change the end-of-stream query.
    protected object GetEndOfStreamSourceKey(string? streamName)
        => CreateEndOfStreamSourceKey(GetType(), _connectionString, Schema.SchemaName, streamName);

    protected override async ValueTask<SqlConnection> OpenConnection(CancellationToken cancellationToken)
        => await ConnectionFactory.GetConnection(_connectionString, cancellationToken).NoContext();

    /// <inheritdoc />
    /// <remarks>The identity of the Messages table is seeded with zero.</remarks>
    protected override long FirstGlobalPosition => 0;

    protected override bool IsTransient(Exception exception) => exception is SqlException sqlException && TransientErrorNumbers.Contains(sqlException.Number);

    // ReSharper disable once StaticMemberInGenericType

    static readonly List<int> TransientErrorNumbers = [4060, 40197, 40501, 40613, 49918, 49919, 49920, 11001];

    protected override bool IsStopping(Exception exception)
        => exception switch {
            OperationCanceledException => true,
            SqlException sqlException => sqlException.Message.Contains("Operation cancelled by user.") ||
                sqlException.Number == 3980 && sqlException.Message.Contains("Operation cancelled by user."),
            _ => false
        };

    /// <inheritdoc />
    /// <remarks>
    /// Inserts a tombstone at the gap position, for which the login needs the ALTER permission on the Messages table.
    /// When it fails, the subscription tries again until the gap is skipped or released by its age.
    /// </remarks>
    protected override async ValueTask<GapHandlingResult> HandleGapTimeout(long gapPosition, long currentStart, CancellationToken cancellationToken) {
        try {
            await using var connection = await OpenConnection(cancellationToken).NoContext();

            await using var cmd = connection.GetStoredProcCommand(Schema.TryInsertTombstone)
                .Add("@gap_position", SqlDbType.BigInt, gapPosition)
                .Add("@stream_name", SqlDbType.NVarChar, SqlServerSubscriptionConstants.TombstoneStream)
                .Add("@message_type", SqlDbType.NVarChar, SqlServerSubscriptionConstants.TombstoneMessageType)
                .Add("@message_id", SqlDbType.UniqueIdentifier, Guid.NewGuid());
            var result = cmd.Parameters.Add("@result", SqlDbType.Int);
            result.Direction = ParameterDirection.ReturnValue;
            await cmd.ExecuteNonQueryAsync(cancellationToken).NoContext();

            // Zero means that the position is filled or was already taken. Otherwise, an append might still be open.
            return result.Value is 0 ? GapHandlingResult.Resolved : GapHandlingResult.Pending;
        } catch (Exception e) {
            // SqlClient reports cancellation in different ways, and the polling loop stops by itself when it's cancelled
            if (!cancellationToken.IsCancellationRequested) {
                Log.WarnLog?.Log(e, "Failed to insert a tombstone at global position {Position}", gapPosition);
            }

            return GapHandlingResult.Failed;
        }
    }

    protected override bool ShouldSkipEvent(PersistedEvent evt)
        => evt is { StreamName: SqlServerSubscriptionConstants.TombstoneStream, MessageType: SqlServerSubscriptionConstants.TombstoneMessageType };
}

public static class SqlServerSubscriptionConstants {
    public const string TombstoneStream      = "__tombstones__";
    public const string TombstoneMessageType = "$tombstone";
}

public abstract record SqlServerSubscriptionBaseOptions : SqlSubscriptionOptionsBase {
    protected SqlServerSubscriptionBaseOptions() => Schema = SqlServer.Schema.DefaultSchema;
    public string? ConnectionString { get; set; }
}
