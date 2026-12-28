// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using Eventuous.Sql.Base.Subscriptions;
using Eventuous.SqlServer.Projections;
using Eventuous.SqlServer.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Filters;

namespace Eventuous.Tests.SqlServer.Subscriptions;

public record GapHandlingAttempt(long Position, GapHandlingResult Result);

/// <summary>
/// The real subscription, which also records the outcome of each attempt to handle a gap.
/// </summary>
public class RecordingAllStreamSubscription(
        SqlServerAllStreamSubscriptionOptions options,
        ICheckpointStore                      checkpointStore,
        ConsumePipe                           consumePipe,
        ILoggerFactory?                       loggerFactory     = null,
        IEventSerializer?                     eventSerializer   = null,
        IMetadataSerializer?                  metaSerializer    = null,
        SqlServerConnectionOptions?           connectionOptions = null
    )
    : SqlServerAllStreamSubscription(options, checkpointStore, consumePipe, loggerFactory, eventSerializer, metaSerializer, connectionOptions) {
    public ConcurrentQueue<GapHandlingAttempt> Attempts { get; } = new();

    protected override async ValueTask<GapHandlingResult> HandleGapTimeout(long gapPosition, long currentStart, CancellationToken cancellationToken) {
        var result = await base.HandleGapTimeout(gapPosition, currentStart, cancellationToken);
        Attempts.Enqueue(new(gapPosition, result));

        return result;
    }
}
