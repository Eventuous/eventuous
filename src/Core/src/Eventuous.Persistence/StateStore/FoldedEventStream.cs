// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Read stream result, which includes stream events and the state instance built from those events.
/// </summary>
/// <typeparam name="T">State type</typeparam>
[PublicAPI]
public record FoldedEventStream<T> where T : State<T>, new() {
    public FoldedEventStream(StreamName streamName, ExpectedStreamVersion streamVersion, object[] events) {
        StreamName    = streamName;
        StreamVersion = streamVersion;
        Events        = events;
        State         = events.Aggregate(new T(), (state, o) => state.When(o));
    }

    public StreamName            StreamName    { get; }
    public ExpectedStreamVersion StreamVersion { get; }

    /// <summary>
    /// Events the state was built from. If the state is declared with replay points, these can be only the events from the newest one on.
    /// </summary>
    public object[] Events { get; }

    public T State { get; init; }

    internal LoadOrigin? Origin { get; init; }
}