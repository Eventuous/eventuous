// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Testing;

namespace Eventuous.Tests;

public class InMemoryEventStoreTests {
    static readonly StreamName Stream = new("Test-1");

    [Test]
    [Arguments(0, long.MaxValue, 3, new long[] { 4, 3, 2 })]
    [Arguments(0, long.MaxValue, 100, new long[] { 4, 3, 2, 1, 0 })]
    [Arguments(0, 2L, 2, new long[] { 2, 1 })]
    [Arguments(2, long.MaxValue, 100, new long[] { 4, 3, 2 })]
    [Arguments(2, 1L, 100, new long[0])]
    [Arguments(5, long.MaxValue, 100, new long[0])]
    public async Task ShouldReadBackwards(int truncateAt, long start, int count, long[] expected, CancellationToken cancellationToken) {
        var store = new InMemoryEventStore();

        await store.AppendEvents(
            Stream,
            ExpectedStreamVersion.NoStream,
            [.. Enumerable.Range(0, 5).Select(x => new NewStreamEvent(Guid.NewGuid(), x, new()))],
            cancellationToken
        );
        await store.TruncateStream(Stream, new(truncateAt), ExpectedStreamVersion.Any, cancellationToken);

        var events = await store.ReadEventsBackwards(Stream, new(start), count, true, cancellationToken);

        await Assert.That(events.Select(x => x.Revision).SequenceEqual(expected)).IsTrue();
        await Assert.That(events.Select(x => (long)(int)x.Payload!).SequenceEqual(expected)).IsTrue();
    }
}
