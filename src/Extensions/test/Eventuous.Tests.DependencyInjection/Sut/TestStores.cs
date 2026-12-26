using Eventuous.Testing;

namespace Eventuous.Tests.DependencyInjection.Sut;

public interface ICountDisposals {
    int Disposals { get; }
}

public class DisposableStore : InMemoryEventStore, IDisposable, ICountDisposals {
    public int Disposals { get; private set; }

    public void Dispose() => Disposals++;
}

public class AsyncDisposableStore : InMemoryEventStore, IAsyncDisposable, ICountDisposals {
    public int Disposals { get; private set; }

    public ValueTask DisposeAsync() {
        Disposals++;

        return ValueTask.CompletedTask;
    }
}

public interface IMissingDependency;

/// <summary>
/// The container can't create it, so it fails build-time validation when registered.
/// </summary>
public class UnconstructableStore(IMissingDependency dependency) : InMemoryEventStore {
    public IMissingDependency Dependency { get; } = dependency;
}

/// <summary>
/// Records every call it gets. It's disposable, so it's never exposed directly.
/// </summary>
public sealed class RecordingStore : IEventStore, IDisposable {
    public static readonly AppendEventsResult            SingleResult = new(42, 7);
    public static readonly AppendEventsResult[]          MultiResult  = [new(43, 8), new(44, 9)];
    public static readonly IAsyncEnumerable<StreamEvent> Forwards     = Empty();
    public static readonly IAsyncEnumerable<StreamEvent> Backwards    = Empty();

    public List<object[]> Calls { get; } = [];

    public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
        Calls.Add([nameof(ReadEvents), stream, start, count, cancellationToken]);

        return Forwards;
    }

    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
        Calls.Add([nameof(ReadEventsBackwards), stream, start, count, cancellationToken]);

        return Backwards;
    }

    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        ) {
        Calls.Add([nameof(AppendEvents), stream, expectedVersion, events, cancellationToken]);

        return Task.FromResult(SingleResult);
    }

    public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken) {
        Calls.Add([nameof(AppendEvents), appends, cancellationToken]);

        return Task.FromResult(MultiResult);
    }

    public Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken = default) {
        Calls.Add([nameof(StreamExists), stream, cancellationToken]);

        return Task.FromResult(true);
    }

    public Task TruncateStream(
            StreamName             stream,
            StreamTruncatePosition truncatePosition,
            ExpectedStreamVersion  expectedVersion,
            CancellationToken      cancellationToken = default
        ) {
        Calls.Add([nameof(TruncateStream), stream, truncatePosition, expectedVersion, cancellationToken]);

        return Task.CompletedTask;
    }

    public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken = default) {
        Calls.Add([nameof(DeleteStream), stream, expectedVersion, cancellationToken]);

        return Task.CompletedTask;
    }

    public void Dispose() { }

    static async IAsyncEnumerable<StreamEvent> Empty() {
        await Task.CompletedTask;

        yield break;
    }
}
