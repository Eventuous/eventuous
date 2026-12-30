// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;

namespace Eventuous.ElasticSearch.Store;

public class ElasticEventStore(IElasticClient client, ElasticEventStoreOptions? options = null) : IEventStore {
    readonly ElasticEventStoreOptions _options = options ?? new ElasticEventStoreOptions();

    public async Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        ) {
        var streamName = stream.ToString();
        var documents  = events.Select((@event, i) => AsDocument(@event, i + expectedVersion.Value)).ToArray();
        var bulk       = new BulkDescriptor(_options.IndexName).CreateMany(documents).Refresh(Refresh.WaitFor);
        var result     = await client.BulkAsync(bulk, cancellationToken);

        return result.IsValid
            ? new AppendEventsResult(0, documents.Last().StreamPosition + 1)
            : throw new ApplicationException($"Unable to add events: {result.DebugInformation}");

        PersistedEvent AsDocument(NewStreamEvent evt, long position)
            => new(
                evt.Id.ToString(),
                TypeMap.Instance.GetTypeName(evt.Payload!),
                position + 1,
                "application/json",
                streamName,
                (ulong)position + 1,
                evt.Payload,
                evt.Metadata.ToHeaders(),
                DateTime.UtcNow
            );
    }

    public async IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, [EnumeratorCancellation] CancellationToken cancellationToken) {
        var response = await ReadEventsInternal(
            q => q.Bool(
                b => b.Must(
                    mu => mu.Term(x => x.Stream, stream.ToString()),
                    mu => mu.Range(r => r.Field(x => x.StreamPosition).GreaterThanOrEquals(start.Value))
                )
            ),
            count,
            SortOrder.Ascending,
            cancellationToken
        );

        if (response.Length == 0 && !await StreamExists(stream, cancellationToken)) {
            throw new StreamNotFound(stream);
        }

        foreach (var evt in response) yield return evt;
    }

    public async IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, [EnumeratorCancellation] CancellationToken cancellationToken) {
        var response = await ReadEventsInternal(
            q => q.Bool(
                b => b.Must(
                    mu => mu.Term(x => x.Stream, stream.ToString()),
                    mu => mu.Range(r => r.Field(x => x.StreamPosition).LessThanOrEquals(start.Value))
                )
            ),
            count,
            SortOrder.Descending,
            cancellationToken
        );

        if (response.Length == 0 && !await StreamExists(stream, cancellationToken)) {
            throw new StreamNotFound(stream);
        }

        foreach (var evt in response) yield return evt;
    }

    public async Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken) {
        var response = await ReadEventsInternal(
            q => q.Bool(b => b.Must(mu => mu.Term(x => x.Stream, stream.ToString()))),
            1,
            SortOrder.Ascending,
            cancellationToken
        );

        return response.Length == 1;
    }

    async Task<StreamEvent[]> ReadEventsInternal(Func<QueryContainerDescriptor<PersistedEvent>, QueryContainer> query, int count, SortOrder order, CancellationToken cancellationToken) {
        // Without sorting, a page could have any of the matching events
        var response = await client.SearchAsync<PersistedEvent>(
            d => d.Index(_options.IndexName).Query(query).Sort(s => s.Field(f => f.Field(x => x.StreamPosition).Order(order))).Take(count),
            cancellationToken
        );

        if (!response.IsValid) throw new ApplicationException($"Unable to read events: {response.DebugInformation}");

        return [
            .. response.Documents
                .Select(x => new StreamEvent(
                        Guid.Parse(x.MessageId),
                        x.Message,
                        Metadata.FromHeaders(x.Metadata),
                        x.ContentType,
                        x.StreamPosition,
                        x.Created
                    )
                )
        ];
    }

    public Task TruncateStream(
            StreamName             stream,
            StreamTruncatePosition truncatePosition,
            ExpectedStreamVersion  expectedVersion,
            CancellationToken      cancellationToken
        ) => throw new NotImplementedException();

    public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken)
        => throw new NotImplementedException();
}

[PublicAPI]
public record ElasticEventStoreOptions {
    public string IndexName { get; init; } = "eventlog";
}
