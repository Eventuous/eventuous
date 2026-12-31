// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Describes where a state was loaded from, to find out if a snapshot can be stored after new events are applied to it.
/// It isn't derived from the loaded events, because user code can change them.
/// </summary>
/// <param name="Target">Target of the load</param>
/// <param name="Version">Version of the stream returned by the load</param>
/// <param name="SinceReplayPoint">Number of business events after the replay point, or in the whole stream if there's none</param>
sealed record LoadOrigin(PersistenceTarget Target, ExpectedStreamVersion Version, int SinceReplayPoint) {
    /// <summary>
    /// Origin of a new state, for a stream that doesn't exist
    /// </summary>
    public static LoadOrigin New(PersistenceTarget target) => new(target, ExpectedStreamVersion.NoStream, 0);
}

/// <summary>
/// State to create a snapshot from.
/// </summary>
/// <param name="Origin">Where the state was loaded from, before it got the new events</param>
/// <param name="State">Final state, with all the new events</param>
readonly record struct SnapshotSource(LoadOrigin Origin, object State);
