// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Checkpoints;

namespace Eventuous.Sql.Base.Subscriptions;

/// <summary>
/// Converts checkpoints to and from the value of the position column in the checkpoints table.
/// </summary>
public static class StoredCheckpoint {
    // Null can't be used, as the row is added without a position when the checkpoint is read for the first time
    const long StartOfStream = -1;

    /// <summary>
    /// Creates a checkpoint from the stored position.
    /// </summary>
    /// <param name="checkpointId">Checkpoint identifier</param>
    /// <param name="position">Value of the position column, or null if there's none</param>
    public static Checkpoint ToCheckpoint(string checkpointId, long? position)
        => position switch {
            null          => Checkpoint.Empty(checkpointId),
            StartOfStream => Checkpoint.StartOfStream(checkpointId),
            _             => new(checkpointId, (ulong)position)
        };

    /// <summary>
    /// Returns the value to store in the position column, or null when there's nothing to store.
    /// </summary>
    /// <param name="checkpoint">Checkpoint to store</param>
    public static long? ToPosition(Checkpoint checkpoint)
        => checkpoint.Position is { } position ? (long)position
            : checkpoint.IsStartOfStream ? StartOfStream
            : null;
}
