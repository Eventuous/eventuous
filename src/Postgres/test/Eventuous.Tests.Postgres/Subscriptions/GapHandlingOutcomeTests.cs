// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Postgresql.Subscriptions;
using Eventuous.Sql.Base.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using Npgsql;

namespace Eventuous.Tests.Postgres.Subscriptions;

/// <summary>
/// The tombstone waits for an append that is still open, and gives up when a timeout expires. Both gap timeouts have
/// passed long before the append is committed, but its event must not be skipped.
/// </summary>
public abstract class OpenAppendIsNotSkipped(TombstonesFixture fixture) : SubscriptionTestBase(fixture) {
    [Test]
    public async Task ShouldDeliverOpenAppendAfterBothTimeouts(CancellationToken cancellationToken) {
        // Without the timeouts that the fixture sets for the subscription
        await using var connection = new NpgsqlConnection(fixture.Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);

        var slowEvent = TestEvent.Create();
        await using var transaction = await fixture.AppendWithoutCommit(connection, new("slow-stream"), slowEvent, cancellationToken);
        await fixture.AppendTestEvent(new("fast-stream"));
        await fixture.StartSubscription();

        await Assert.That(await fixture.WaitForTwoPendingAttempts(1, cancellationToken)).IsGreaterThanOrEqualTo(2);
        await Assert.That(fixture.Handler.Handled.Count).IsEqualTo(0);

        await transaction.CommitAsync(cancellationToken);

        await Assert.That(await fixture.WaitForHandled(2, TimeSpan.FromSeconds(20), cancellationToken)).IsEqualTo(2);
        await Assert.That(fixture.Handler.Handled.Count(x => x.Equals(slowEvent))).IsEqualTo(1);
        await fixture.StopSubscription();
        await Assert.That(await fixture.CountTombstones()).IsEqualTo(0);
        await Assert.That(fixture.DropCount).IsEqualTo(0);
    }

    protected static void ConfigureOptions(PostgresAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapSkipTimeoutMs     = 200;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}

[NotInParallel]
[InheritsTests]
public class OpenAppendWithLockTimeout() : OpenAppendIsNotSkipped(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, "Options=-c lock_timeout=500");
}

[NotInParallel]
[InheritsTests]
public class OpenAppendWithStatementTimeout() : OpenAppendIsNotSkipped(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, "Options=-c statement_timeout=1000");
}

/// <summary>
/// Npgsql reports its own timeout with an exception that isn't a <see cref="PostgresException"/>.
/// </summary>
[NotInParallel]
[InheritsTests]
public class OpenAppendWithCommandTimeout() : OpenAppendIsNotSkipped(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, "Command Timeout=1");
}

[NotInParallel]
public class GapHandlingWithOneConnection() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, "Maximum Pool Size=2;Timeout=2");

    [Test]
    public async Task ShouldFillGap(CancellationToken cancellationToken) {
        await Fixture.ArrangePermanentGap(new("test-stream-one-connection"));

        // Creating the schema needs two connections, so the pool can't be smaller. This leaves one for the subscription.
        await using var taken = await Fixture.DataSource.OpenConnectionAsync(cancellationToken);
        await Fixture.StartSubscription();

        await Assert.That(await Fixture.WaitForHandled(5, TimeSpan.FromSeconds(20), cancellationToken)).IsEqualTo(5);

        await Fixture.StopSubscription();
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(1);
    }

    static void ConfigureOptions(PostgresAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}

/// <summary>
/// The gap can't be filled when the function is missing or the login has no permission to use it, and nothing shows that
/// the append is still open. The skip timeout still applies then.
/// </summary>
[NotInParallel]
public class FailedGapHandlingWithSkipTimeout() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions);

    const int SkipTimeoutMs = 3000;

    [Test]
    public async Task ShouldSkipGapAfterSkipTimeout(CancellationToken cancellationToken) {
        await Fixture.ArrangePermanentGap(new("test-stream-failed-handling"));
        await Fixture.Execute($"drop function {Fixture.SchemaName}.try_insert_tombstone");
        await Fixture.StartSubscription();

        await Task.Delay(SkipTimeoutMs / 2, cancellationToken);
        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(2);
        await Assert.That(Fixture.IsDropped).IsFalse();

        await Assert.That(await Fixture.WaitForHandled(5, TimeSpan.FromSeconds(20), cancellationToken)).IsEqualTo(5);
        await Fixture.StopSubscription();
    }

    static void ConfigureOptions(PostgresAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapSkipTimeoutMs     = SkipTimeoutMs;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}

/// <summary>
/// A failed attempt says nothing about the other positions in the same gap, where an append might still be open.
/// </summary>
[NotInParallel]
public class FailedGapHandlingBeforeOpenAppend() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, "Options=-c lock_timeout=500");

    [Test]
    public async Task ShouldOnlySkipFailedPosition(CancellationToken cancellationToken) {
        await Fixture.InsertGap(new("rolled-back-stream"), -1);
        await Fixture.Execute($"alter table {Fixture.SchemaName}.messages add constraint reject_tombstone check (global_position <> 1)");

        await using var connection = new NpgsqlConnection(Fixture.Container.GetConnectionString());
        await connection.OpenAsync(cancellationToken);

        var slowEvent = TestEvent.Create();
        await using var transaction = await Fixture.AppendWithoutCommit(connection, new("slow-stream"), slowEvent, cancellationToken);
        await Fixture.AppendTestEvent(new("fast-stream"));
        await Fixture.StartSubscription();

        await Assert.That(await Fixture.WaitForTwoPendingAttempts(2, cancellationToken)).IsGreaterThanOrEqualTo(2);
        await Assert.That(Fixture.GapHandlingAttempts).Contains(new GapHandlingAttempt(1, GapHandlingResult.Failed));
        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(0);

        await transaction.CommitAsync(cancellationToken);

        await Assert.That(await Fixture.WaitForHandled(2, TimeSpan.FromSeconds(20), cancellationToken)).IsEqualTo(2);
        await Assert.That(Fixture.Handler.Handled.Count(x => x.Equals(slowEvent))).IsEqualTo(1);
        await Fixture.StopSubscription();
        await Assert.That(Fixture.DropCount).IsEqualTo(0);
    }

    static void ConfigureOptions(PostgresAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapSkipTimeoutMs     = 200;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}

/// <summary>
/// Each position gets its own attempt, but all of them were missing since the gap was found, so the skip timeout doesn't
/// start again for each one.
/// </summary>
[NotInParallel]
public class FailedGapHandlingOfWideGap() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions);

    const int Positions = 20;

    [Test]
    public async Task ShouldSkipAllPositionsAfterOneSkipTimeout(CancellationToken cancellationToken) {
        await Fixture.ArrangePermanentGap(new("test-stream-wide-gap"), Positions);
        await Fixture.Execute($"drop function {Fixture.SchemaName}.try_insert_tombstone");
        await Fixture.StartSubscription();

        await Assert.That(await Fixture.WaitForHandled(5, TimeSpan.FromSeconds(20), cancellationToken)).IsEqualTo(5);
        await Fixture.StopSubscription();

        var attempted = Fixture.GapHandlingAttempts.Select(x => x.Position).Distinct().ToArray();
        await Assert.That(attempted).IsEquivalentTo(Enumerable.Range(3, Positions).Select(x => (long)x));
    }

    static void ConfigureOptions(PostgresAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapSkipTimeoutMs     = 2000;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}

/// <summary>
/// Filling a position in the middle of a gap doesn't change how long the rest of the gap has been missing.
/// </summary>
[NotInParallel]
public class PartlyFailedGapHandlingOfWideGap() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions);

    const int Positions = 20;

    [Test]
    public async Task ShouldSkipFailedPositionsAfterOneSkipTimeout(CancellationToken cancellationToken) {
        await Fixture.ArrangePermanentGap(new("test-stream-partly-filled-gap"), Positions);

        await Fixture.Execute(
            $"alter table {Fixture.SchemaName}.messages add constraint reject_odd check (message_type <> '{PostgresSubscriptionConstants.TombstoneMessageType}' or global_position % 2 = 0)"
        );
        await Fixture.StartSubscription();

        // Waiting for the skip timeout at each failed position would take twice as long
        await Assert.That(await Fixture.WaitForHandled(5, TimeSpan.FromSeconds(10), cancellationToken)).IsEqualTo(5);
        await Fixture.StopSubscription();
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(Positions / 2);
    }

    static void ConfigureOptions(PostgresAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapSkipTimeoutMs     = 2000;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}
