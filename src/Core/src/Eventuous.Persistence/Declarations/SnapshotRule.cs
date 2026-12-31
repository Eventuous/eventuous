// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;

namespace Eventuous;

/// <summary>
/// Rule to create snapshots of a state
/// </summary>
/// <param name="EventType">Domain type of the snapshot</param>
/// <param name="Every">Number of business events since the replay point that makes a snapshot due</param>
/// <param name="OrAfter">Business events that make a snapshot due by themselves</param>
/// <param name="Create">Function that creates the snapshot from the final state</param>
sealed record SnapshotRule(Type EventType, int Every, FrozenSet<Type> OrAfter, Func<object, object?> Create) {
    /// <summary>
    /// Checks if a snapshot is due after storing the new events. Only events after the last replay point count.
    /// </summary>
    /// <param name="sinceReplayPoint">Number of business events in the stream after its last replay point</param>
    /// <param name="newEvents">New domain events</param>
    /// <param name="replayFrom">Business events that are replay points too</param>
    public bool IsDue(int sinceReplayPoint, IReadOnlyCollection<object> newEvents, FrozenSet<Type> replayFrom) {
        var count   = sinceReplayPoint;
        var isAfter = false;

        foreach (var type in newEvents.Select(x => x.GetType())) {
            if (replayFrom.Contains(type)) {
                count   = 0;
                isAfter = false;
            }
            else {
                count++;
                isAfter |= OrAfter.Contains(type);
            }
        }

        return isAfter || count >= Every;
    }
}
