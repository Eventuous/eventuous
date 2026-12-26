// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.SqlServer.Subscriptions;
using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Eventuous.Tests.Subscriptions.Base;

namespace Eventuous.Tests.SqlServer.Subscriptions;

[NotInParallel]
public class StreamSubscriptionPaging() : SubscriptionTestBase(Fixture) {
    const int PageSize   = 4;
    const int BatchSize  = 3;
    const int BatchCount = 7;

    static readonly StreamName Stream = new("paged-stream");

    static readonly PagingFixture Fixture = new();

    /// <summary>
    /// Reads a stream that takes several pages, the last one incomplete, and shares the table with another stream.
    /// </summary>
    [Test]
    public async Task SqlServer_ShouldReadAllPagesInStreamOrder(CancellationToken cancellationToken) {
        List<object> expected = [];

        for (var i = 0; i < BatchCount; i++) {
            expected.AddRange(await AppendBatch(Stream));
            await AppendBatch(new("other-stream"));
        }

        await Fixture.StartSubscription();

        var deadline = DateTime.UtcNow.AddSeconds(10);

        while (Fixture.Handler.Handled.Count < expected.Count && DateTime.UtcNow < deadline) await Task.Delay(50, cancellationToken);

        await Fixture.StopSubscription();

        await Assert.That(Fixture.Handler.Handled.SequenceEqual(expected)).IsTrue();

        async Task<BookingEvents.BookingImported[]> AppendBatch(StreamName stream) {
            var events = Enumerable.Range(0, BatchSize).Select(_ => Helpers.CreateEvent()).ToArray();
            await Fixture.AppendEvents(stream, [.. events], ExpectedStreamVersion.Any);

            return events;
        }
    }

    class PagingFixture() : SubscriptionFixture<SqlServerStreamSubscription, SqlServerStreamSubscriptionOptions, TestEventHandler>(
        opt => {
            opt.Stream      = Stream;
            opt.MaxPageSize = PageSize;
        },
        false
    ) {
        public new TestEventHandler Handler             => base.Handler;
        public new ValueTask        StartSubscription() => base.StartSubscription();
        public new ValueTask        StopSubscription()  => base.StopSubscription();
    }
}
