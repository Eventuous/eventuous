// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using Eventuous.Postgresql;
using Eventuous.Postgresql.Subscriptions;
using Eventuous.Sql.Base.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Filters;
using Npgsql;

namespace Eventuous.Tests.Postgres.Subscriptions;

public record GapHandlingAttempt(long Position, GapHandlingResult Result);

/// <summary>
/// The real subscription, which also records the outcome of each attempt to handle a gap.
/// </summary>
public class RecordingAllStreamSubscription(
        NpgsqlDataSource                     dataSource,
        PostgresAllStreamSubscriptionOptions options,
        ICheckpointStore                     checkpointStore,
        ConsumePipe                          consumePipe,
        ILoggerFactory?                      loggerFactory   = null,
        IEventSerializer?                    eventSerializer = null,
        IMetadataSerializer?                 metaSerializer  = null,
        PostgresStoreOptions?                storeOptions    = null
    )
    : PostgresAllStreamSubscription(dataSource, options, checkpointStore, consumePipe, loggerFactory, eventSerializer, metaSerializer, storeOptions) {
    public ConcurrentQueue<GapHandlingAttempt> Attempts { get; } = new();

    protected override async ValueTask<GapHandlingResult> HandleGapTimeout(long gapPosition, long currentStart, CancellationToken cancellationToken) {
        var result = await base.HandleGapTimeout(gapPosition, currentStart, cancellationToken);
        Attempts.Enqueue(new(gapPosition, result));

        return result;
    }
}
