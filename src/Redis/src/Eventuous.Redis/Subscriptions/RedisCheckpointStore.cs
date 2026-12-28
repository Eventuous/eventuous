// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Logging;
using Microsoft.Extensions.Logging;

namespace Eventuous.Redis.Subscriptions;

public class RedisCheckpointStore(GetRedisDatabase getDatabase, ILoggerFactory? loggerFactory) : ICheckpointStore {
    public async ValueTask<Checkpoint> GetLastCheckpoint(string checkpointId, CancellationToken cancellationToken) {
        Logger.ConfigureIfNull(checkpointId, loggerFactory);
        var position = await getDatabase().StringGetAsync(checkpointId).NoContext();

        var checkpoint = position.IsNull ? Checkpoint.Empty(checkpointId)
            : position == StartOfStream  ? Checkpoint.StartOfStream(checkpointId)
                                           : new(checkpointId, Convert.ToUInt64(position));
        Logger.Current.CheckpointLoaded(this, checkpoint);
        return checkpoint;
    }

    public async ValueTask<Checkpoint> StoreCheckpoint(Checkpoint checkpoint, bool force, CancellationToken cancellationToken) {
        if (checkpoint.IsEmpty) return checkpoint;

        await getDatabase().StringSetAsync(checkpoint.Id, checkpoint.Position ?? (RedisValue)StartOfStream).NoContext();
        return checkpoint;
    }

    const long StartOfStream = -1;
}
