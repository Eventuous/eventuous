// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.SqlServer.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Data.SqlClient;

namespace Eventuous.Tests.SqlServer.Subscriptions;

/// <summary>
/// The tombstone gives up when the append is still open. Both gap timeouts have passed long before the append is
/// committed, but its event must not be skipped.
/// </summary>
[NotInParallel]
public class OpenAppendIsNotSkipped() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, readCommittedSnapshot: true);

    [Test]
    public async Task ShouldDeliverOpenAppendAfterBothTimeouts(CancellationToken cancellationToken) {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);

        var slowEvent = TestEvent.Create();
        await using var transaction = await Fixture.AppendWithoutCommit(connection, new("slow-stream"), slowEvent, cancellationToken);
        await Fixture.AppendTestEvent(new("fast-stream"));
        await Fixture.StartSubscription();

        // Long enough for several attempts to fill the position, all of which must give up
        await Task.Delay(4000, cancellationToken);
        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(0);
        await Assert.That(Fixture.IsDropped).IsFalse();

        await transaction.CommitAsync(cancellationToken);

        await Assert.That(await Fixture.WaitForHandled(2, cancellationToken)).IsEqualTo(2);
        await Assert.That(Fixture.Handler.Handled.Count(x => x.Equals(slowEvent))).IsEqualTo(1);
        await Fixture.StopSubscription();
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(0);
    }

    static void ConfigureOptions(SqlServerAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapSkipTimeoutMs     = 200;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}

[NotInParallel]
public class GapHandlingWithOneConnection() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, "Max Pool Size=1;Connect Timeout=2");

    [Test]
    public async Task ShouldFillGap(CancellationToken cancellationToken) {
        await Fixture.AppendThenBurnPosition(new("stream-a"));
        await Fixture.AppendTestEvent(new("stream-b"));
        await Fixture.StartSubscription();

        await Assert.That(await Fixture.WaitForHandled(2, cancellationToken)).IsEqualTo(2);

        await Fixture.StopSubscription();
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(1);
    }

    static void ConfigureOptions(SqlServerAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs  = 200;
        options.GapAgeThresholdMs     = null; // the gap must not be released by age
        options.Polling.MinIntervalMs = 50;
        options.Polling.MaxIntervalMs = 50;
    }
}

/// <summary>
/// The gap can't be filled when the procedure is missing or the login has no permission to use it, and nothing shows that
/// the append is still open. The skip timeout still applies then.
/// </summary>
[NotInParallel]
public class FailedGapHandlingWithSkipTimeout() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions);

    const int SkipTimeoutMs = 3000;

    [Test]
    public async Task ShouldSkipGapAfterSkipTimeout(CancellationToken cancellationToken) {
        await Fixture.ExecuteScalar<int>($"DROP PROCEDURE {Fixture.SchemaName}.try_insert_tombstone; SELECT 1;");
        await Fixture.AppendThenBurnPosition(new("stream-a"));
        await Fixture.AppendTestEvent(new("stream-b"));
        await Fixture.StartSubscription();

        await Task.Delay(SkipTimeoutMs / 2, cancellationToken);
        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(1);
        await Assert.That(Fixture.IsDropped).IsFalse();

        await Assert.That(await Fixture.WaitForHandled(2, cancellationToken)).IsEqualTo(2);
        await Fixture.StopSubscription();
    }

    static void ConfigureOptions(SqlServerAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapSkipTimeoutMs     = SkipTimeoutMs;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}
