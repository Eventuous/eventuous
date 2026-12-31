// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

[PublicAPI]
[Obsolete("Use IEventReader extension functions to load state")]
public class StateStore(IEventReader eventReader, IEventSerializer? serializer = null) : IStateStore {
    readonly IEventReader     _eventReader = Ensure.NotNull(eventReader);
    readonly IEventSerializer _serializer  = serializer ?? EventSerializer.Default;

    [Obsolete("Use IEventReader.LoadState<T> instead")]
    public async Task<T> LoadState<T>(StreamName stream, CancellationToken cancellationToken) where T : State<T>, new() {
        var target = StreamResolver.ForStream<T>(null, _eventReader, null, stream);
        var state  = new T();

        // Folds events as they arrive, so the whole stream is never kept in memory
        await foreach (var streamEvent in _eventReader.ReadStreamToEnd(target.Stream, StreamReadPosition.Start, cancellationToken: cancellationToken).NoContext(cancellationToken)) {
            if (SnapshotMark.IsSnapshot(streamEvent)) continue;

            // Without a state profile, events that could not be deserialized have no payload, and this function always skipped them
            if (TypedPersistence.GetPayload(streamEvent, target) is { } evt) state = state.When(evt);
        }

        return state;
    }
}
