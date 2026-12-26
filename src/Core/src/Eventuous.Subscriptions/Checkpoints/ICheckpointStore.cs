// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.Checkpoints;

[PublicAPI]
public interface ICheckpointStore {
    ValueTask<Checkpoint> GetLastCheckpoint(string checkpointId, CancellationToken cancellationToken);

    /// <summary>
    /// Stores the checkpoint.
    /// </summary>
    /// <param name="checkpoint">
    /// Checkpoint to store. It has no position when <see cref="Checkpoint.IsStartOfStream"/> is set. A store that
    /// can't persist that must ignore such a checkpoint; the subscription that starts from the latest position on an
    /// empty stream might then skip events after a restart.
    /// </param>
    /// <param name="force">Store the checkpoint immediately, without batching or delay</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The stored checkpoint</returns>
    ValueTask<Checkpoint> StoreCheckpoint(Checkpoint checkpoint, bool force, CancellationToken cancellationToken);
}