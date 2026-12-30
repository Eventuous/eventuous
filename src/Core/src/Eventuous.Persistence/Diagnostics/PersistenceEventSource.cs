// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.Tracing;

// ReSharper disable MemberCanBePrivate.Global

namespace Eventuous.Diagnostics;

[EventSource(Name = $"{DiagnosticName.BaseName}.persistence")]
public class PersistenceEventSource : EventSource {
    public static readonly PersistenceEventSource Log = new();

    const int UnableToLoadStreamId     = 1;
    const int UnableToStoreAggregateId = 5;
    const int UnableToReadAggregateId  = 6;
    const int UnableToAppendEventsId   = 7;
    const int SnapshotSkippedId        = 8;
    const int UnableToCreateSnapshotId = 9;

    [NonEvent]
    public void UnableToLoadAggregate<T, TState>(StreamName streamName, Exception exception) where T : Aggregate<TState> where TState : State<TState>, new() {
        if (IsEnabled(EventLevel.Warning, EventKeywords.All)) UnableToLoadAggregate(typeof(T).Name, streamName, exception.ToString());
    }

    [NonEvent]
    public void UnableToStoreAggregate<T, TState>(StreamName streamName, Exception exception) where T : Aggregate<TState> where TState : State<TState>, new() {
        if (IsEnabled(EventLevel.Warning, EventKeywords.All)) UnableToStoreAggregate(typeof(T).Name, streamName, exception.ToString());
    }

    [NonEvent]
    public void UnableToAppendEvents(string stream, Exception exception) {
        if (IsEnabled(EventLevel.Warning, EventKeywords.All)) UnableToAppendEvents(stream, exception.ToString());
    }

    [NonEvent]
    public void UnableToLoadStream(StreamName streamName, Exception exception) {
        if (IsEnabled(EventLevel.Warning, EventKeywords.All)) UnableToLoadStream(streamName, exception.ToString());
    }

    [NonEvent]
    internal void SnapshotSkipped(Type stateType, StreamName streamName, long revision, Exception exception) {
        if (IsEnabled(EventLevel.Warning, EventKeywords.All)) SnapshotSkipped(stateType.Name, streamName, revision.ToString(), exception.ToString());
    }

    [NonEvent]
    internal void UnableToCreateSnapshot(Type stateType, StreamName streamName, Exception exception) {
        if (IsEnabled(EventLevel.Error, EventKeywords.All)) UnableToCreateSnapshot(stateType.Name, streamName, exception.ToString());
    }

    [Event(UnableToAppendEventsId, Message = "Unable to append events to {0}: {1}", Level = EventLevel.Error)]
    void UnableToAppendEvents(string stream, string exception) => WriteEvent(UnableToAppendEventsId, stream, exception);

    [Event(UnableToStoreAggregateId, Message = "Unable to store aggregate {0} to stream {2}: {3}", Level = EventLevel.Warning)]
    void UnableToStoreAggregate(string type, string stream, string exception) => WriteEvent(UnableToStoreAggregateId, type, stream, exception);

    [Event(UnableToReadAggregateId, Message = "Unable to read aggregate {0} with from stream {1}: {2}", Level = EventLevel.Warning)]
    void UnableToLoadAggregate(string type, string stream, string exception) => WriteEvent(UnableToReadAggregateId, type, stream, exception);

    [Event(UnableToLoadStreamId, Message = "Unable to load stream {0}: {1}", Level = EventLevel.Warning)]
    void UnableToLoadStream(string stream, string exception) => WriteEvent(UnableToLoadStreamId, stream, exception);

    [Event(SnapshotSkippedId, Message = "Skipped the snapshot of {0} in stream {1} at revision {2}, it cannot be converted: {3}", Level = EventLevel.Warning)]
    void SnapshotSkipped(string state, string stream, string revision, string exception) => WriteEvent(SnapshotSkippedId, state, stream, revision, exception);

    [Event(UnableToCreateSnapshotId, Message = "Unable to create a snapshot of {0} for stream {1}, only the events are stored: {2}", Level = EventLevel.Error)]
    void UnableToCreateSnapshot(string state, string stream, string exception) => WriteEvent(UnableToCreateSnapshotId, state, stream, exception);
}
