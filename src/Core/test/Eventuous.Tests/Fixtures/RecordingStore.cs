// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Testing;

namespace Eventuous.Tests.Fixtures;

/// <summary>
/// Counts reads and writes of an in-memory store
/// </summary>
class RecordingStore : IEventStore {
    public InMemoryEventStore Inner         { get; } = new();
    public int                Reads         { get; private set; }
    public int                Writes        { get; private set; }
    public Exception?         AppendFailure { get; set; }

    public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
        Reads++;

        return Inner.ReadEvents(stream, start, count, cancellationToken);
    }

    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
        Reads++;

        return Inner.ReadEventsBackwards(stream, start, count, cancellationToken);
    }

    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        ) {
        Writes++;

        return AppendFailure == null
            ? Inner.AppendEvents(stream, expectedVersion, events, cancellationToken)
            : Task.FromException<AppendEventsResult>(AppendFailure);
    }

    public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken) {
        Writes++;

        return Inner.AppendEvents(appends, cancellationToken);
    }

    public Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken) => Inner.StreamExists(stream, cancellationToken);

    public Task TruncateStream(
            StreamName             stream,
            StreamTruncatePosition truncatePosition,
            ExpectedStreamVersion  expectedVersion,
            CancellationToken      cancellationToken
        )
        => Inner.TruncateStream(stream, truncatePosition, expectedVersion, cancellationToken);

    public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken)
        => Inner.DeleteStream(stream, expectedVersion, cancellationToken);
}
