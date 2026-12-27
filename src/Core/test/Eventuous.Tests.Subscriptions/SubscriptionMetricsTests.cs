// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.Metrics;
using Eventuous.Subscriptions.Diagnostics;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

[NotInParallel]
public class SubscriptionMetricsTests {
    [Test]
    public void Gap_gauges_stop_emitting_when_the_subscription_becomes_inactive() {
        var gapCounts = new List<long>();
        var gapTimes  = new List<double>();

        using var listener = new MeterListener {
            InstrumentPublished = (instrument, l) => {
                if (instrument.Name is SubscriptionMetrics.GapCountMetricName or SubscriptionMetrics.GapTimeMetricName)
                    l.EnableMeasurementEvents(instrument);
            }
        };
        listener.SetMeasurementEventCallback<long>(
            (instrument, value, _, _) => {
                if (instrument.Name == SubscriptionMetrics.GapCountMetricName) gapCounts.Add(value);
            }
        );
        listener.SetMeasurementEventCallback<double>(
            (instrument, value, _, _) => {
                if (instrument.Name == SubscriptionMetrics.GapTimeMetricName) gapTimes.Add(value);
            }
        );
        listener.Start();

        var active = true;
        GetSubscriptionEndOfStream measure = _ => active
            ? ValueTask.FromResult(new EndOfStream("sub1", 42, DateTime.UtcNow))
            : ValueTask.FromResult(EndOfStream.Invalid);

        using var metrics = new SubscriptionMetrics([measure]);

        // Active: the gap count populates the cache and both gauges emit.
        listener.RecordObservableInstruments();

        gapCounts.Count.ShouldBe(1);
        gapTimes.Count.ShouldBe(1);

        // Demoted: neither gauge may emit — the cached reading must not leak out as a frozen value.
        active = false;
        gapCounts.Clear();
        gapTimes.Clear();

        listener.RecordObservableInstruments();

        gapCounts.ShouldBeEmpty();
        gapTimes.ShouldBeEmpty("a demoted instance must not keep emitting a frozen time-lag reading");
    }
}
