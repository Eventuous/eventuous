using System.Runtime.CompilerServices;

namespace Eventuous.Tests.Application;

/// <summary>
/// Event store that throws the given exceptions on read or append, and delegates to the inner store otherwise
/// </summary>
sealed class FaultyStore(IEventStore inner, Exception? onRead = null, Exception? onAppend = null) : IEventStore {
    public Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken) => inner.StreamExists(stream, cancellationToken);

    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        )
        => onAppend != null ? Task.FromException<AppendEventsResult>(onAppend) : inner.AppendEvents(stream, expectedVersion, events, cancellationToken);

    public async IAsyncEnumerable<StreamEvent> ReadEvents(
            StreamName                                 stream,
            StreamReadPosition                         start,
            int                                        count,
            [EnumeratorCancellation] CancellationToken cancellationToken
        ) {
        if (onRead != null) throw onRead;

        await foreach (var evt in inner.ReadEvents(stream, start, count, cancellationToken)) yield return evt;
    }

    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task TruncateStream(StreamName stream, StreamTruncatePosition truncatePosition, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken)
        => throw new NotSupportedException();

    public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken)
        => throw new NotSupportedException();
}
