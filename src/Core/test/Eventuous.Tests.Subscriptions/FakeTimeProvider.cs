// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// A manually-advanced clock: time only moves when a test says so, so lease budgets can be scanned
/// deterministically instead of sleeping through them. Delays that run on real time (Task.Delay,
/// CancelAfter) are unaffected — only timestamp reads follow the fake clock.
/// </summary>
sealed class FakeTimeProvider : TimeProvider {
    long _timestamp;

    public override long TimestampFrequency => TimeSpan.TicksPerSecond;
    public override long GetTimestamp()     => _timestamp;
    public TimeSpan    Elapsed             => TimeSpan.FromTicks(_timestamp);

    public void Advance(TimeSpan delay) => _timestamp += delay.Ticks;
}
