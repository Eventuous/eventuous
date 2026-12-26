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
        var loaded = await TypedPersistence.Load(_eventReader, target, true, cancellationToken).NoContext();

        // Without a state profile, events that could not be deserialized have no payload, and this function always skipped them
        return loaded.Events.OfType<object>().Aggregate(new T(), (state, evt) => state.When(evt));
    }
}
