// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

// ReSharper disable CoVariantArrayConversion

using System.Runtime.CompilerServices;
using System.Runtime.Serialization;
using System.Text.Json;
using Eventuous.Tools;
using Microsoft.Extensions.Logging.Abstractions;
using static Eventuous.DeserializationResult;
using static Eventuous.Diagnostics.PersistenceEventSource;

namespace Eventuous.KurrentDB;

/// <summary>
/// EventStoreDB implementation of <see cref="IEventStore"/>
/// </summary>
[Obsolete("Use KurrentDBEventStore instead")]
public class EsdbEventStore : KurrentDBEventStore {
    /// <summary>
    /// Initialize the event store with the given client
    /// </summary>
    /// <param name="client">EventStoreDB client instance</param>
    /// <param name="serializer">Optional event serializer. When not provided, the default serializer will be used.</param>
    /// <param name="metaSerializer">Optional metadata serializer. When not provided, the default serializer will be used.</param>
    /// <param name="logger">Optional logger</param>
    public EsdbEventStore(
            KurrentDBClient               client,
            IEventSerializer?             serializer     = null,
            IMetadataSerializer?          metaSerializer = null,
            ILogger<KurrentDBEventStore>? logger         = null
        ) : base(
        client,
        serializer,
        metaSerializer,
        logger
    ) { }

    /// <summary>
    /// Initialize the event store with the given client settings. Will create the client instance.
    /// </summary>
    /// <param name="clientSettings">Client settings to be used to create a new client instance</param>
    /// <param name="serializer">Optional event serializer. When not provided, the default serializer will be used.</param>
    /// <param name="metaSerializer">Optional metadata serializer. When not provided, the default serializer will be used.</param>
    /// <param name="logger">Optional logger</param>
    public EsdbEventStore(
            KurrentDBClientSettings       clientSettings,
            IEventSerializer?             serializer     = null,
            IMetadataSerializer?          metaSerializer = null,
            ILogger<KurrentDBEventStore>? logger         = null
        ) : base(
        clientSettings,
        serializer,
        metaSerializer,
        logger
    ) { }
}

/// <summary>
/// EventStoreDB implementation of <see cref="IEventStore"/>
/// </summary>
public partial class KurrentDBEventStore : IEventStore {
    readonly ILogger<KurrentDBEventStore> _logger;
    readonly KurrentDBClient              _client;
    readonly IEventSerializer             _serializer;
    readonly IMetadataSerializer          _metaSerializer;

    /// <summary>
    /// Initialize the event store with the given client
    /// </summary>
    /// <param name="client">EventStoreDB client instance</param>
    /// <param name="serializer">Optional event serializer. When not provided, the default serializer will be used.</param>
    /// <param name="metaSerializer">Optional metadata serializer. When not provided, the default serializer will be used.</param>
    /// <param name="logger">Optional logger</param>
    public KurrentDBEventStore(
            KurrentDBClient               client,
            IEventSerializer?             serializer     = null,
            IMetadataSerializer?          metaSerializer = null,
            ILogger<KurrentDBEventStore>? logger         = null
        ) {
        _client         = Ensure.NotNull(client);
        _serializer     = serializer     ?? EventSerializer.Default;
        _metaSerializer = metaSerializer ?? DefaultMetadataSerializer.Instance;
        _logger         = logger         ?? NullLogger<KurrentDBEventStore>.Instance;
    }

    /// <summary>
    /// Initialize the event store with the given client settings. Will create the client instance.
    /// </summary>
    /// <param name="clientSettings">Client settings to be used to create a new client instance</param>
    /// <param name="serializer">Optional event serializer. When not provided, the default serializer will be used.</param>
    /// <param name="metaSerializer">Optional metadata serializer. When not provided, the default serializer will be used.</param>
    /// <param name="logger">Optional logger</param>
    public KurrentDBEventStore(
            KurrentDBClientSettings       clientSettings,
            IEventSerializer?             serializer     = null,
            IMetadataSerializer?          metaSerializer = null,
            ILogger<KurrentDBEventStore>? logger         = null
        ) : this(new KurrentDBClient(Ensure.NotNull(clientSettings)), serializer, metaSerializer, logger) { }

    /// <inheritdoc/>
    public async Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken = default) {
        var read = _client.ReadStreamAsync(Direction.Backwards, stream, StreamPosition.End, 1, cancellationToken: cancellationToken);

        using var readState = read.ReadState;

        var state = await readState.NoContext();

        return state == ReadState.Ok;
    }

    /// <inheritdoc/>
    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken = default
        ) {
        var proposedEvents = events.Select(ToEventData);

        var deadline = TimeSpan.FromSeconds(60);

        var resultTask = _client.AppendToStreamAsync(stream, ToStreamState(expectedVersion), proposedEvents, deadline: deadline, cancellationToken: cancellationToken);

        return TryExecute(
            async () => {
                var result = await resultTask.NoContext();

                return new AppendEventsResult(result.LogPosition.CommitPosition, result.NextExpectedStreamState.ToInt64());
            },
            stream,
            true,
            () => new("Unable to appends events to {Stream}", stream),
            (s, ex) => {
                Log.UnableToAppendEvents(stream, ex);

                return new AppendToStreamException(s, ex);
            },
            cancellationToken
        );

        EventData ToEventData(NewStreamEvent streamEvent) {
            var (eventType, contentType, payload) = _serializer.SerializeEvent(streamEvent.Payload!);

            return new(
                Uuid.FromGuid(streamEvent.Id),
                eventType,
                payload,
                _metaSerializer.Serialize(streamEvent.Metadata),
                contentType
            );
        }
    }

    /// <inheritdoc/>
    public Task<AppendEventsResult[]> AppendEvents(
            IReadOnlyCollection<NewStreamAppend> appends,
            CancellationToken                    cancellationToken = default
        ) {
        if (appends.Count == 0) return Task.FromResult(Array.Empty<AppendEventsResult>());

        return TryExecute(
            async () => {
                var requests = appends.Select(a => new AppendStreamRequest(
                        a.StreamName,
                        ToStreamState(a.ExpectedVersion),
                        a.Events.Select(ToEventData)
                    )
                );

                var result = await _client.MultiStreamAppendAsync(ToAsyncEnumerable(requests), cancellationToken).NoContext();

                var responseMap = new Dictionary<string, long>();

                foreach (var resp in result.Responses ?? []) {
                    responseMap[resp.Stream] = resp.StreamRevision;
                }

                return appends.Select(a => {
                            var streamName = a.StreamName.ToString();

                            return responseMap.TryGetValue(streamName, out var revision)
                                ? new AppendEventsResult((ulong)result.Position, revision)
                                : throw new InvalidOperationException($"No response received for stream {streamName}");
                        }
                    )
                    .ToArray();
            },
            string.Join(", ", appends.Select(a => a.StreamName.ToString())),
            true,
            () => new("Unable to append events to multiple streams"),
            (s, ex) => {
                Log.UnableToAppendEvents(s, ex);

                return new AppendToStreamException(s, ex);
            },
            cancellationToken
        );

        // ReSharper disable once AsyncMethodWithoutAwait
        static async IAsyncEnumerable<AppendStreamRequest> ToAsyncEnumerable(IEnumerable<AppendStreamRequest> source) {
            foreach (var item in source) {
                yield return item;
            }
        }

        EventData ToEventData(NewStreamEvent streamEvent) {
            var (eventType, contentType, payload) = _serializer.SerializeEvent(streamEvent.Payload!);

            return new(
                Uuid.FromGuid(streamEvent.Id),
                eventType,
                payload,
                _metaSerializer.Serialize(streamEvent.Metadata),
                contentType
            );
        }
    }

    /// <inheritdoc/>
    public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken = default)
        => EnumerateStream(
            (from, remaining) => _client.ReadStreamAsync(Direction.Forwards, stream, from ?? start.AsStreamPosition(), remaining, cancellationToken: cancellationToken),
            forwards: true,
            stream,
            count,
            () => new("Unable to read {Count} starting at {Start} events from {Stream}", count, start, stream),
            cancellationToken
        );

    /// <inheritdoc/>
    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken = default)
        => EnumerateStream(
            (from, remaining) => _client.ReadStreamAsync(Direction.Backwards, stream, from ?? start.AsStreamPosition(), remaining, cancellationToken: cancellationToken),
            forwards: false,
            stream,
            count,
            () => new("Unable to read {Count} events backwards from {Stream}", count, stream),
            cancellationToken
        );

    // Events are yielded as they arrive from the server, so a read holds at most one
    // deserialized event at a time, regardless of the requested count.
    // Non-deserializable system events are skipped and compensated for with follow-up
    // reads, so the enumeration delivers `count` events unless the stream end is reached —
    // paged readers rely on a short read meaning the end of the stream.
    // The exception mapping wraps each advance of the source enumerator instead of the whole
    // loop because iterators can't yield from inside a try block with a catch clause.
    async IAsyncEnumerable<StreamEvent> EnumerateStream(
            Func<StreamPosition?, int, IAsyncEnumerable<ResolvedEvent>> read,
            bool                                                        forwards,
            string                                                      stream,
            int                                                         count,
            Func<ErrorInfo>                                             getError,
            [EnumeratorCancellation] CancellationToken                  cancellationToken
        ) {
        var             remaining = count;
        StreamPosition? from      = null;

        while (remaining > 0) {
            var  requested = remaining;
            var  received  = 0;
            long lastRaw   = 0;

            await using var enumerator = read(from, requested).GetAsyncEnumerator(cancellationToken);

            while (true) {
                bool         moved;
                StreamEvent? streamEvent = null;

                try {
                    moved = await enumerator.MoveNextAsync().NoContext();

                    if (moved) {
                        received++;
                        lastRaw     = enumerator.Current.OriginalEventNumber.ToInt64();
                        streamEvent = ToStreamEvent(enumerator.Current);
                    }
                } catch (StreamNotFoundException) {
                    LogStreamStreamNotFound(stream);

                    throw new StreamNotFound(stream);
                } catch (OperationCanceledException) {
                    throw;
                } catch (Exception ex) when (cancellationToken.IsCancellationRequested) {
                    throw new OperationCanceledException(ex.Message, ex, cancellationToken);
                } catch (Exception ex) {
                    var (message, args) = getError();
                    // ReSharper disable once TemplateIsNotCompileTimeConstantProblem
#pragma warning disable CA2254
                    _logger.LogWarning(ex, message, args);
#pragma warning restore CA2254

                    throw new ReadFromStreamException(stream, ex);
                }

                if (!moved) break;

                if (streamEvent != null) {
                    remaining--;

                    yield return streamEvent.Value;
                }
            }

            // Fewer events received than requested means the stream end was reached
            if (received < requested) yield break;

            // Nothing was skipped and the requested count is delivered
            if (remaining == 0) yield break;

            // Reading backwards can't continue past the first stream event
            if (!forwards && lastRaw == 0) yield break;

            from = StreamPosition.FromInt64(forwards ? lastRaw + 1 : lastRaw - 1);
        }
    }

    /// <inheritdoc/>
    public Task TruncateStream(
            StreamName             stream,
            StreamTruncatePosition truncatePosition,
            ExpectedStreamVersion  expectedVersion,
            CancellationToken      cancellationToken
        ) {
        var truncateBefore = truncatePosition.AsStreamPosition();
        var metaStream     = SystemStreams.MetastreamOf(stream);

        return TryExecute(
            async () => {
                // The metadata can only be replaced as a whole, so when it changes after it's read, it must be read again
                for (var attempt = 1; attempt <= MaxTruncateAttempts; attempt++) {
                    if (await TryTruncate().NoContext()) return true;
                }

                throw new InvalidOperationException($"Metadata of stream {stream} kept changing during {MaxTruncateAttempts} attempts to truncate the stream");
            },
            stream,
            expectedVersion.ExistingStream,
            () => new("Unable to truncate stream {Stream} at {Position}", stream, truncatePosition),
            (s, ex) => new TruncateStreamException(s, ex),
            cancellationToken
        );

        // Returns false if the metadata changed after it was read
        async Task<bool> TryTruncate() {
            // Deleting a stream changes its metadata. Reading the metadata before the stream version ensures that
            // a stream deleted after the version check isn't restored by the metadata write.
            var (current, metaState) = await ReadStreamMetadata(metaStream, cancellationToken).NoContext();
            var currentVersion = await GetStreamVersion(stream, cancellationToken).NoContext();

            if (currentVersion == ExpectedStreamVersion.NoStream && expectedVersion.ExistingStream) throw new StreamNotFoundException(stream);

            if (expectedVersion != ExpectedStreamVersion.Any && currentVersion != expectedVersion) {
                throw new WrongExpectedVersionException(stream, ToStreamState(expectedVersion), ToStreamState(currentVersion));
            }

            // Setting the metadata of a missing stream would hide events appended to it later
            if (currentVersion == ExpectedStreamVersion.NoStream) return true;

            ArgumentOutOfRangeException.ThrowIfGreaterThan(truncatePosition.Value, currentVersion.Value + 1, nameof(truncatePosition));

            var metadata = SetTruncateBefore(current, truncateBefore);

            if (expectedVersion == ExpectedStreamVersion.Any) return await TryWriteMetadata(metadata, metaState).NoContext();

            var expectedState = ToStreamState(expectedVersion);

            // The stream can change after the version is read, so the server checks the version again when it writes the metadata
            try {
                await _client.AppendRecordsAsync(
                        [new(metaStream, new(Uuid.NewUuid(), "$metadata", metadata))],
                        [new ConsistencyCheck.StreamStateCheck(stream, expectedState), new ConsistencyCheck.StreamStateCheck(metaStream, metaState)],
                        cancellationToken
                    )
                    .NoContext();

                return true;
            } catch (AppendConsistencyViolationException e) when (e.Violations.All(x => x.Stream == metaStream)) {
                return false;
            } catch (InvalidOperationException) {
                // The client throws this before sending anything when the server doesn't support AppendRecords (before KurrentDB 26.1).
                // The version check isn't atomic there: truncation can also hide events appended after the version is read.
                return await TryWriteMetadata(metadata, metaState).NoContext();
            }
        }

        // The expected state is the state of the metadata stream, which has its own revisions
        async Task<bool> TryWriteMetadata(byte[] metadata, StreamState expectedState) {
            using var json = JsonDocument.Parse(metadata);

            // Custom metadata is written as is, including the system values
            var result = await _client.SetStreamMetadataAsync(
                    stream,
                    expectedState,
                    new(customMetadata: json),
                    options => options.ThrowOnAppendFailure = false,
                    cancellationToken: cancellationToken
                )
                .NoContext();

            return result is not WrongExpectedVersionResult;
        }
    }

    const int MaxTruncateAttempts = 10;

    // Reads the metadata as is because the client can't read custom values that are objects or arrays
    async Task<(ReadOnlyMemory<byte> Metadata, StreamState State)> ReadStreamMetadata(string metaStream, CancellationToken cancellationToken) {
        var read = _client.ReadStreamAsync(Direction.Backwards, metaStream, StreamPosition.End, 1, cancellationToken: cancellationToken);

        await foreach (var message in read.Messages.NoContext(cancellationToken)) {
            if (message is StreamMessage.Event(var resolvedEvent)) {
                return (resolvedEvent.Event.Data, StreamState.StreamRevision(resolvedEvent.Event.EventNumber.ToUInt64()));
            }
        }

        return ("{}"u8.ToArray(), StreamState.NoStream);
    }

    static byte[] SetTruncateBefore(ReadOnlyMemory<byte> metadata, StreamPosition truncateBefore) {
        const string truncateBeforeName = "$tb";

        using var json   = JsonDocument.Parse(metadata);
        using var buffer = new MemoryStream();

        using (var writer = new Utf8JsonWriter(buffer)) {
            writer.WriteStartObject();

            foreach (var property in json.RootElement.EnumerateObject().Where(x => !x.NameEquals(truncateBeforeName))) {
                property.WriteTo(writer);
            }

            writer.WriteNumber(truncateBeforeName, truncateBefore.ToInt64());
            writer.WriteEndObject();
        }

        return buffer.ToArray();
    }

    // The server reports the last position even if all the events are truncated and there's nothing to read
    async Task<ExpectedStreamVersion> GetStreamVersion(string stream, CancellationToken cancellationToken) {
        var read = _client.ReadStreamAsync(Direction.Backwards, stream, StreamPosition.End, 1, cancellationToken: cancellationToken);

        await foreach (var message in read.Messages.NoContext(cancellationToken)) {
            switch (message) {
                case StreamMessage.NotFound: return ExpectedStreamVersion.NoStream;
                case StreamMessage.LastStreamPosition(var position): return new(position.ToInt64());
            }
        }

        throw new InvalidOperationException($"The server didn't report the last position of stream {stream}");
    }

    /// <inheritdoc/>
    public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken = default)
        => TryExecute(
            () => _client.DeleteAsync(stream, ToStreamState(expectedVersion), cancellationToken: cancellationToken),
            stream,
            expectedVersion.ExistingStream,
            () => new("Unable to delete stream {Stream}", stream),
            (s, ex) => new DeleteStreamException(s, ex),
            cancellationToken
        );

    async Task<T> TryExecute<T>(
            Func<Task<T>>                      func,
            string                             stream,
            bool                               failIfNotFound,
            Func<ErrorInfo>                    getError,
            Func<string, Exception, Exception> getException,
            CancellationToken                  cancellationToken
        ) {
        try {
            return await func().NoContext();
        } catch (StreamNotFoundException) {
            if (failIfNotFound) {
                LogStreamStreamNotFound(stream);
            }

            throw new StreamNotFound(stream);
        } catch (ArgumentOutOfRangeException) {
            throw;
        } catch (Exception ex) when (!IsVersionConflict(ex) && cancellationToken.IsCancellationRequested) {
            // The client reports a cancelled call as RpcException or AggregateException, depending on the call type
            if (ex is OperationCanceledException) throw;

            throw new OperationCanceledException(ex.Message, ex, cancellationToken);
        } catch (Exception ex) {
            var (message, args) = getError();
            // ReSharper disable once TemplateIsNotCompileTimeConstantProblem
#pragma warning disable CA2254
            _logger.LogWarning(ex, message, args);
#pragma warning restore CA2254
            // Checked first, as getException can log an error, and a conflict isn't one
            if (IsVersionConflict(ex)) throw new OptimisticConcurrencyException(new StreamName(stream), ex);

            throw getException(stream, ex);
        }
    }

    // AppendRecords reports a failed version check with its own exception type
    static bool IsVersionConflict(Exception exception) => exception is WrongExpectedVersionException or AppendConsistencyViolationException;

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static StreamState ToStreamState(ExpectedStreamVersion version)
        => version == ExpectedStreamVersion.NoStream
            ? StreamState.NoStream
            : version == ExpectedStreamVersion.Any
                ? StreamState.Any
                : StreamState.StreamRevision((ulong)version.Value);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    StreamEvent? ToStreamEvent(ResolvedEvent resolvedEvent) {
        var deserialized = _serializer.DeserializeEvent(
            resolvedEvent.Event.Data.Span,
            resolvedEvent.Event.EventType,
            resolvedEvent.Event.ContentType
        );

        return deserialized switch {
            SuccessfullyDeserialized success => AsStreamEvent(success.Payload),
            FailedToDeserialize failed       => HandleFailure(failed),
            _                                => throw new SerializationException("Unknown deserialization result")
        };

        StreamEvent? HandleFailure(FailedToDeserialize failed)
            => resolvedEvent.Event.EventType.StartsWith('$') ? null : throw new SerializationException($"Can't deserialize {resolvedEvent.Event.EventType}: {failed.Error}");

        Metadata? DeserializeMetadata() {
            var meta = resolvedEvent.Event.Metadata.Span;

            try {
                return meta.Length == 0 ? null : _metaSerializer.Deserialize(meta);
            } catch (MetadataDeserializationException e) {
                LogFailedToDeserializeMetadataAtStreamPosition(resolvedEvent.Event.EventStreamId, resolvedEvent.Event.EventNumber, e);

                return null;
            }
        }

        StreamEvent AsStreamEvent(object payload)
            => new(
                resolvedEvent.Event.EventId.ToGuid(),
                payload,
                DeserializeMetadata() ?? new Metadata(),
                resolvedEvent.Event.ContentType,
                resolvedEvent.Event.EventNumber.ToInt64(),
                resolvedEvent.Event.Created
            );
    }

    record ErrorInfo(string Message, params object[] Args);

    [LoggerMessage(LogLevel.Warning, "Stream {stream} not found")]
    partial void LogStreamStreamNotFound(string stream);

    [LoggerMessage(LogLevel.Warning, "Failed to deserialize metadata at {stream}:{position}")]
    partial void LogFailedToDeserializeMetadataAtStreamPosition(string stream, StreamPosition position, Exception ex);
}
