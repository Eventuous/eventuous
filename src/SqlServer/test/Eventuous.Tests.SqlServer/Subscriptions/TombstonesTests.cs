// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.SqlServer.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Data.SqlClient;

namespace Eventuous.Tests.SqlServer.Subscriptions;

[NotInParallel]
public class TombstonesCreationTests() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions);

    [Test]
    public async Task ShouldDeliverEventAfterFailedAppend(CancellationToken cancellationToken) {
        await Fixture.StartSubscription();
        await Fixture.AppendThenBurnPosition(new("stream-a"));
        await Fixture.AppendTestEvent(new("stream-b"));

        await Assert.That(await Fixture.WaitForHandled(2, cancellationToken)).IsEqualTo(2);
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(1);

        await Fixture.StopSubscription();
    }

    [Test]
    public async Task ShouldFillEveryGapAndNotDeliverTombstones(CancellationToken cancellationToken) {
        await Fixture.AppendThenBurnPosition(new("stream-a"));
        await Fixture.AppendThenBurnPosition(new("stream-b"));
        await Fixture.AppendThenBurnPosition(new("stream-c"));
        await Fixture.AppendTestEvent(new("stream-d"));

        await Fixture.StartSubscription();

        // The last event comes after all the tombstones, so they would be handled by then
        await Assert.That(await Fixture.WaitForHandled(4, cancellationToken)).IsEqualTo(4);
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(3);
        await Assert.That(Fixture.Handler.Handled.All(x => x is TestEvent)).IsTrue();

        await Fixture.StopSubscription();
    }

    /// <summary>
    /// The polling query is still open when the subscription fills the gap. With more data than the client buffers, the
    /// server stops in the middle of the read, and the locks of that read must not block the tombstone.
    /// </summary>
    [Test]
    [Arguments(100)]
    [Arguments(20_000)]
    public async Task ShouldFillGapBeforeLargeBacklog(int payloadSize, CancellationToken cancellationToken) {
        const int count = 900;

        await Fixture.AppendThenBurnPosition(new("stream-a"));

        var events = Enumerable.Range(0, count).Select(i => new NewStreamEvent(Guid.NewGuid(), new TestEvent(new('x', payloadSize), i), new()));
        await Fixture.EventStore.AppendEvents(new("stream-b"), ExpectedStreamVersion.NoStream, [.. events], cancellationToken);

        await Fixture.StartSubscription();

        await Assert.That(await Fixture.WaitForHandled(count + 1, cancellationToken)).IsEqualTo(count + 1);
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(1);

        await Fixture.StopSubscription();
    }

    /// <summary>
    /// An existing database might not have the procedure, or the login might not have the permission it needs.
    /// </summary>
    [Test]
    public async Task ShouldKeepRunningAndRetryWhenTombstoneFails(CancellationToken cancellationToken) {
        var definition = await Fixture.ExecuteScalar<string>($"SELECT OBJECT_DEFINITION(OBJECT_ID(N'{Fixture.SchemaName}.try_insert_tombstone'))");
        await Fixture.ExecuteScalar<int>($"DROP PROCEDURE {Fixture.SchemaName}.try_insert_tombstone; SELECT 1;");

        await Fixture.AppendThenBurnPosition(new("stream-a"));
        await Fixture.AppendTestEvent(new("stream-b"));
        await Fixture.StartSubscription();

        await Task.Delay(2000, cancellationToken);
        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(1);
        await Assert.That(Fixture.IsDropped).IsFalse();

        await Fixture.ExecuteScalar<int>($"EXEC(N'{definition.Replace("'", "''")}'); SELECT 1;");

        await Assert.That(await Fixture.WaitForHandled(2, cancellationToken)).IsEqualTo(2);

        await Fixture.StopSubscription();
    }

    static void ConfigureOptions(SqlServerAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 500;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}

[NotInParallel]
public class NoTombstonesByDefaultTest() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions);

    const int AgeThresholdMs = 5000;

    [Test]
    public async Task ShouldHoldGapUntilAgeThresholdWithoutTombstone(CancellationToken cancellationToken) {
        await Fixture.AppendThenBurnPosition(new("stream-a"));
        await Fixture.AppendTestEvent(new("stream-b"));
        await Fixture.StartSubscription();

        await Assert.That(await Fixture.WaitForHandled(1, cancellationToken)).IsEqualTo(1);
        await Task.Delay(AgeThresholdMs / 5, cancellationToken);
        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(1);

        await Assert.That(await Fixture.WaitForHandled(2, cancellationToken)).IsEqualTo(2);
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(0);

        await Fixture.StopSubscription();
    }

    static void ConfigureOptions(SqlServerAllStreamSubscriptionOptions options) => options.GapAgeThresholdMs = AgeThresholdMs;
}

/// <summary>
/// Reads don't wait for uncommitted rows here, so an append that is still open looks the same as a rolled back one.
/// </summary>
[NotInParallel]
public class TombstoneAndOpenAppendTests() : SubscriptionTestBase(Fixture) {
    static readonly TombstonesFixture Fixture = new(ConfigureOptions, readCommittedSnapshot: true);

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldLetOpenAppendDecide(bool commit, CancellationToken cancellationToken) {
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

        if (commit) await transaction.CommitAsync(cancellationToken);
        else await transaction.RollbackAsync(cancellationToken);

        var expected = commit ? 2 : 1;
        await Assert.That(await Fixture.WaitForHandled(expected, cancellationToken)).IsEqualTo(expected);

        // Nothing is delivered twice
        await Task.Delay(1000, cancellationToken);
        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(expected);
        await Assert.That(Fixture.Handler.Handled.Count(x => x.Equals(slowEvent))).IsEqualTo(commit ? 1 : 0);
        await Assert.That(await Fixture.CountTombstones()).IsEqualTo(commit ? 0 : 1);

        await Fixture.StopSubscription();
    }

    static void ConfigureOptions(SqlServerAllStreamSubscriptionOptions options) {
        options.GapHandlingTimeoutMs = 200;
        options.GapAgeThresholdMs    = null; // the gap must not be released by age
    }
}
