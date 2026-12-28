// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Runtime.CompilerServices;
using Eventuous.Diagnostics.Metrics;

namespace Eventuous.Diagnostics.Tracing;

[PublicAPI]
public abstract class BaseTracer {
    protected static readonly DiagnosticSource MetricsSource = new DiagnosticListener(PersistenceMetrics.ListenerName);

    protected abstract string ComponentName { get; }

    static readonly KeyValuePair<string, object?>[] DefaultTags = EventuousDiagnostics.Tags
        .Concat([new(TelemetryTags.Db.System, "eventstore")])
        .ToArray();

    protected async Task<T> Trace<T>(StreamName stream, string operation, Func<Task<T>> task) {
        using var activity = StartActivity(stream, operation);
        using var measure  = StartMeasure(operation);

        try {
            var result = await task().NoContext();
            activity?.SetActivityStatus(ActivityStatus.Ok());

            return result;
        } catch (Exception e) {
            activity?.SetActivityStatus(ActivityStatus.Error(e));
            measure?.SetError();

            throw;
        }
    }

    protected async Task Trace(StreamName stream, string operation, Func<Task> task) {
        using var activity = StartActivity(stream, operation);
        using var measure  = StartMeasure(operation);

        try {
            await task().NoContext();
            activity?.SetActivityStatus(ActivityStatus.Ok());
        } catch (Exception e) {
            activity?.SetActivityStatus(ActivityStatus.Error(e));
            measure?.SetError();

            throw;
        }
    }

    protected async IAsyncEnumerable<T> TraceEnumerable<T>(
            StreamName                                 stream,
            string                                     operation,
            IAsyncEnumerable<T>                        source,
            [EnumeratorCancellation] CancellationToken cancellationToken = default
        ) {
        using var activity = StartActivity(stream, operation);
        using var measure  = StartMeasure(operation);

        var enumerator = source.GetAsyncEnumerator(cancellationToken);

        await using (enumerator.NoContext()) {
            while (true) {
                bool moved;

                try {
                    moved = await enumerator.MoveNextAsync().NoContext();
                } catch (Exception e) {
                    activity?.SetActivityStatus(ActivityStatus.Error(e));
                    measure?.SetError();

                    throw;
                }

                if (!moved) break;

                yield return enumerator.Current;
            }
        }

        activity?.SetActivityStatus(ActivityStatus.Ok());
    }

    // Nobody listening means nothing to record, so skip the measure and its context rather than allocate both.
    private protected Measure? StartMeasure(string operation)
        => MetricsSource.IsEnabled(Measure.EventName)
            ? Measure.Start(MetricsSource, new PersistenceMetricsContext(ComponentName, operation))
            : null;

    protected static Activity? StartActivity(StreamName stream, string operationName) {
        if (!EventuousDiagnostics.Enabled) return null;

        var streamName = stream.ToString();

        var activity = EventuousDiagnostics.ActivitySource.CreateActivity(
            $"{Constants.Components.EventStore}.{operationName}/{streamName}",
            ActivityKind.Server,
            parentContext: default,
            DefaultTags,
            idFormat: ActivityIdFormat.W3C
        );

        if (activity is { IsAllDataRequested: true }) {
            activity.SetTag(TelemetryTags.Db.Operation, operationName);
            activity.SetTag(TelemetryTags.Eventuous.Stream, streamName);
        }

        return activity?.Start();
    }
}
