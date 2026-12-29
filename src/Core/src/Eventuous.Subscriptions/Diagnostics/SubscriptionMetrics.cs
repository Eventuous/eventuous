// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics;
using System.Diagnostics.Metrics;
using Eventuous.Diagnostics;
using Eventuous.Diagnostics.Metrics;

// ReSharper disable ConvertClosureToMethodGroup
// ReSharper disable ConvertToLocalFunction
// ReSharper disable ParameterTypeCanBeEnumerable.Local

namespace Eventuous.Subscriptions.Diagnostics;

using Context;
using static SubscriptionsEventSource;

[PublicAPI]
public sealed class SubscriptionMetrics : IWithCustomTags, IDisposable {
    const string MetricPrefix = DiagnosticName.BaseName;
    const string Category     = "subscription";

    public static readonly string MeterName = EventuousDiagnostics.GetMeterName(Category);

    public const string GapCountMetricName    = $"{MetricPrefix}.{Category}.gap.count";
    public const string GapTimeMetricName     = $"{MetricPrefix}.{Category}.gap.seconds";
    public const string ProcessingRateName    = $"{MetricPrefix}.{Category}.duration";
    public const string ErrorCountName        = $"{MetricPrefix}.{Category}.errors.count";
    public const string CheckpointQueueLength = $"{MetricPrefix}.{Category}.pendingCheckpoint.count";

    public const string SubscriptionIdTag = "subscription-id";
    public const string MessageTypeTag    = "message-type";
    public const string PartitionIdTag    = "partition";
    public const string EventHandlerTag   = "event-handler";

    public const string ListenerName = $"{DiagnosticName.BaseName}.{Category}";

    public SubscriptionMetrics(IEnumerable<GetSubscriptionEndOfStream> measures) {
        var getGaps = measures.ToArray();

        // Replaced as a whole and never mutated, so gap time always sees the result of complete collections.
        IReadOnlyDictionary<string, EndOfStream> streams = new Dictionary<string, EndOfStream>();
        var  publishLock         = new object();
        long lastCollection      = 0;
        long publishedCollection = 0;

        ObserveMetric<long> observeGapValues = () => ObserveGapValues(getGaps);

        _meter.CreateObservableGauge(
            GapCountMetricName,
            () => TryObserving(GapCountMetricName, observeGapValues),
            "events",
            "Gap between the last processed event and the stream tail"
        );

        _meter.CreateObservableGauge(
            GapTimeMetricName,
            () => TryObserving(GapTimeMetricName, () => ObserveTimeValues()),
            "s",
            "Subscription time lag, seconds"
        );

        _meter.CreateObservableGauge(
            CheckpointQueueLength,
            () => TryObserving(CheckpointQueueLength, () => _checkpointMetrics.Record()),
            "events",
            "Number of pending checkpoints"
        );

        var duration   = _meter.CreateHistogram<double>(ProcessingRateName, "ms", "Processing duration, milliseconds");
        var errorCount = _meter.CreateCounter<long>(ErrorCountName, "events", "Number of event processing failures");

        _listener = new(ListenerName, duration, errorCount, GetTags);

        return;

        IEnumerable<Measurement<double>> ObserveTimeValues()
            => Volatile.Read(ref streams).Values.Select(
                x => Measure(Math.Round((_checkpointMetrics.GetLastTimestamp(x.SubscriptionId) - x.Timestamp).TotalSeconds), x.SubscriptionId)
            );

        IEnumerable<Measurement<long>> ObserveGapValues(GetSubscriptionEndOfStream[] getEndOfStreams) {
            var collection = Interlocked.Increment(ref lastCollection);

            // Collection-local: neither successful reads nor failures survive into the next scrape.
            Dictionary<object, EndOfStream> sources  = new();
            Dictionary<string, EndOfStream> observed = new();
            List<Measurement<long>>         values   = [];

            foreach (var measure in getEndOfStreams) {
                try {
                    var endOfStream = GetEndOfStream(measure, sources);

                    if (endOfStream == EndOfStream.Invalid) continue;

                    var lastProcessed = _checkpointMetrics.GetLastCommitPosition(endOfStream.SubscriptionId);
                    // Checkpoints can advance beyond the shared tail while other sources are read.
                    // Such a subscription is caught up to this observation, not negatively behind.
                    var gap = endOfStream.Position > lastProcessed ? endOfStream.Position - lastProcessed : 0;
                    values.Add(Measure((long)gap, endOfStream.SubscriptionId));
                    observed[endOfStream.SubscriptionId] = endOfStream;
                } catch (Exception e) {
                    // One broken measure, such as a custom source key that throws, must not affect the others.
                    Log.MetricCollectionFailed("Subscription Gap", e);
                }
            }

            Publish(collection, observed);

            return values;
        }

        EndOfStream GetEndOfStream(GetSubscriptionEndOfStream measure, Dictionary<object, EndOfStream> sources) {
            if (measure.Target is not RegisteredSubscriptionMeasure registration) return ReadEndOfStream(measure);

            if (!sources.TryGetValue(registration.SourceKey, out var endOfStream)) {
                endOfStream = ReadEndOfStream(measure);
                sources.Add(registration.SourceKey, endOfStream);
            }

            return endOfStream == EndOfStream.Invalid ? endOfStream : endOfStream with { SubscriptionId = registration.SubscriptionId };
        }

        void Publish(long collection, Dictionary<string, EndOfStream> observed) {
            lock (publishLock) {
                // Collections can overlap when there are several metric readers. A newer one has already published.
                if (collection < publishedCollection) return;

                // Subscriptions that could not be read this time keep their last known tail.
                foreach (var (id, endOfStream) in streams) observed.TryAdd(id, endOfStream);

                publishedCollection = collection;
                Volatile.Write(ref streams, observed);
            }
        }

        Measurement<T> Measure<T>(T value, string subscriptionId) where T : struct {
            if (_customTags.Length == 0) {
                return new(value, SubTag(subscriptionId));
            }

            var tags = new List<KeyValuePair<string, object?>>(_customTags) { SubTag(subscriptionId) };

            return new(value, tags);
        }

        TagList GetTags(SubscriptionMetricsContext ctx) {
            var subTag = SubTag(ctx.Context.SubscriptionId);

            var tags = new TagList(_customTags) {
                subTag,
                new(MessageTypeTag, ctx.Context.MessageType),
                new(EventHandlerTag, ctx.EventHandler)
            };

            // An event map must not change the tags, so look at the context it got
            var original = ctx.Context is MappedConsumeContext mapped ? mapped.InnerContext : ctx.Context;

            if (original is AsyncConsumeContext asyncConsumeContext) {
                tags.Add(PartitionIdTag, asyncConsumeContext.PartitionId);
            }

            return tags;
        }

        EndOfStream ReadEndOfStream(GetSubscriptionEndOfStream getEndOfStream) {
            using var cts = new CancellationTokenSource(500);

            try {
                var t = getEndOfStream(cts.Token);

                var endOfStream = t.IsCompletedSuccessfully ? t.Result : t.NoContext().GetAwaiter().GetResult();

                // Custom measures can return a default value, which has no subscription ID.
                return string.IsNullOrEmpty(endOfStream.SubscriptionId) ? EndOfStream.Invalid : endOfStream;
            } catch (Exception e) {
                Log.MetricCollectionFailed("Subscription Gap", e);

                return EndOfStream.Invalid;
            }
        }
    }

    static IEnumerable<Measurement<T>> TryObserving<T>(string metric, ObserveMetric<T> observe)
        where T : struct {
        try {
            return observe();
        } catch (Exception e) {
            Log.MetricCollectionFailed(metric, e);
            Activity.Current?.SetStatus(ActivityStatusCode.Error, e.Message);

            return [];
        }
    }

    static KeyValuePair<string, object?> SubTag(object? id) => new(SubscriptionIdTag, id);

    readonly Meter _meter = EventuousDiagnostics.GetMeter(MeterName);

    readonly MetricsListener<SubscriptionMetricsContext> _listener;

    readonly CheckpointCommitMetrics _checkpointMetrics = new();

    KeyValuePair<string, object?>[] _customTags = EventuousDiagnostics.Tags;

    public void SetCustomTags(TagList customTags) => _customTags = [.. _customTags, .. customTags];

    public void Dispose() {
        _listener.Dispose();
        _checkpointMetrics.Dispose();
        _meter.Dispose();
    }

    internal record SubscriptionMetricsContext(string EventHandler, IMessageConsumeContext Context);

    delegate IEnumerable<Measurement<T>> ObserveMetric<T>() where T : struct;
}
