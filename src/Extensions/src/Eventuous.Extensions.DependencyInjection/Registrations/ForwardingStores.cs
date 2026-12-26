// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

// The container disposes every disposable object it gets from a factory, even when another registration owns that object.
// These adapters expose a disposable store without being disposable, so only the store's own registration controls its lifetime.

sealed class ForwardingEventReader(IEventReader reader) : IEventReader {
    public static IEventReader Wrap(IEventReader reader)
        => reader is IDisposable or IAsyncDisposable ? new ForwardingEventReader(reader) : reader;

    public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => reader.ReadEvents(stream, start, count, cancellationToken);

    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => reader.ReadEventsBackwards(stream, start, count, cancellationToken);
}

sealed class ForwardingEventWriter(IEventWriter writer) : IEventWriter {
    public static IEventWriter Wrap(IEventWriter writer)
        => writer is IDisposable or IAsyncDisposable ? new ForwardingEventWriter(writer) : writer;

    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        )
        => writer.AppendEvents(stream, expectedVersion, events, cancellationToken);

    // Must be forwarded: the default implementation appends to one stream at a time, so the store's atomicity would be lost
    public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken)
        => writer.AppendEvents(appends, cancellationToken);
}

sealed class ForwardingEventStore(IEventStore store) : IEventStore {
    public static IEventStore Wrap(IEventStore store)
        => store is IDisposable or IAsyncDisposable ? new ForwardingEventStore(store) : store;

    public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => store.ReadEvents(stream, start, count, cancellationToken);

    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => store.ReadEventsBackwards(stream, start, count, cancellationToken);

    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        )
        => store.AppendEvents(stream, expectedVersion, events, cancellationToken);

    // Must be forwarded: the default implementation appends to one stream at a time, so the store's atomicity would be lost
    public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken)
        => store.AppendEvents(appends, cancellationToken);

    public Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken = default)
        => store.StreamExists(stream, cancellationToken);

    public Task TruncateStream(
            StreamName             stream,
            StreamTruncatePosition truncatePosition,
            ExpectedStreamVersion  expectedVersion,
            CancellationToken      cancellationToken = default
        )
        => store.TruncateStream(stream, truncatePosition, expectedVersion, cancellationToken);

    public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken = default)
        => store.DeleteStream(stream, expectedVersion, cancellationToken);
}
