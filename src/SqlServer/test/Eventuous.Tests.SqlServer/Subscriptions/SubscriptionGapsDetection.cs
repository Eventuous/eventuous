// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.SqlServer.Subscriptions;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Data.SqlClient;
using Testcontainers.MsSql;

namespace Eventuous.Tests.SqlServer.Subscriptions;

[NotInParallel]
public class SubscriptionGapsDetection()
    : SubscriptionGapsDetectionBase<MsSqlContainer, SqlServerAllStreamSubscription, SqlServerAllStreamSubscriptionOptions, SqlServerCheckpointStore>(
        new SnapshotSubscriptionFixture()
    ) {
    [Test]
    public async Task SqlServer_ShouldNotSkipEvents(CancellationToken cancellationToken) {
        await ShouldNotSkipEvents(cancellationToken);
    }
}

[NotInParallel]
public class FirstPositionGapDetection() : SubscriptionTestBase(Fixture) {
    static readonly SnapshotSubscriptionFixture Fixture = new();

    /// <summary>
    /// The first global position in SQL Server is zero, so a subscription that starts from the beginning must wait for it.
    /// </summary>
    [Test]
    public async Task SqlServer_ShouldNotSkipFirstEventWhenItCommitsAfterTheSecond(CancellationToken cancellationToken) {
        await using var connection = new SqlConnection(Fixture.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        await using var transaction = await Fixture.AppendWithoutCommit(connection, new("late-stream"), Helpers.CreateEvent(), cancellationToken);

        var second = await Fixture.AppendEvent(new("early-stream"), Helpers.CreateEvent(), ExpectedStreamVersion.NoStream);
        await Assert.That(second.GlobalPosition).IsEqualTo(1ul);

        await Fixture.StartSubscription();

        // Lets the subscription poll while only the second event is visible
        await Task.Delay(500, cancellationToken);
        await transaction.CommitAsync(cancellationToken);

        var deadline = DateTime.UtcNow.AddSeconds(5);

        while (Fixture.Handler.Handled.Count < 2 && DateTime.UtcNow < deadline) await Task.Delay(50, cancellationToken);

        await Fixture.StopSubscription();

        await Assert.That(Fixture.Handler.Handled.Count).IsEqualTo(2);
    }
}
