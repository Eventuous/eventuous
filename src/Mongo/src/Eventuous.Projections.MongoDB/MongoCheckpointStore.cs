// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Reactive.Linq;
using System.Reactive.Subjects;
using System.Reactive.Threading.Tasks;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Logging;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using MongoDB.Bson.Serialization.Attributes;
using MongoDB.Driver.Linq;
using EventuousCheckpoint = Eventuous.Subscriptions.Checkpoints.Checkpoint;

namespace Eventuous.Projections.MongoDB;

using MongoDefaults = Eventuous.Projections.MongoDB.Tools.MongoDefaults;

/// <summary>
/// Checkpoint store for MongoDB, which stores checkpoints in a collection.
/// Use it when you create read models in MongoDB too.
/// </summary>
public class MongoCheckpointStore(IMongoDatabase database, MongoCheckpointStoreOptions options, ILoggerFactory loggerFactory) : ICheckpointStore, IAsyncDisposable {
    [PublicAPI]
    public MongoCheckpointStore(IMongoDatabase database, ILoggerFactory loggerFactory)
        : this(database, new MongoCheckpointStoreOptions(), loggerFactory) { }

    [PublicAPI]
    public MongoCheckpointStore(IMongoDatabase database, IOptions<MongoCheckpointStoreOptions> options, ILoggerFactory loggerFactory)
        : this(database, options.Value, loggerFactory) { }

    IMongoCollection<Checkpoint> Checkpoints { get; } = Ensure.NotNull(database).GetCollection<Checkpoint>(options.CollectionName);

    public async ValueTask<EventuousCheckpoint> GetLastCheckpoint(string checkpointId, CancellationToken cancellationToken = default) {
        var storedCheckpoint = await Checkpoints.AsQueryable()
            .Where(x => x.Id == checkpointId)
            .SingleOrDefaultAsync(cancellationToken)
            .NoContext();

        var checkpoint = storedCheckpoint?.ToCheckpoint() ?? EventuousCheckpoint.Empty(checkpointId);

        Logger.Current.CheckpointLoaded(this, checkpoint);

        return checkpoint;
    }

    public async ValueTask<EventuousCheckpoint> StoreCheckpoint(EventuousCheckpoint checkpoint, bool force, CancellationToken cancellationToken = default) {
        var writer = _writers.GetOrAdd(checkpoint.Id, _ => new(() => new(options, StoreInternal, LogFailure))).Value;

        // There are no batches after the store is disposed, so what arrives then is stored immediately
        if (force || _disposed || !writer.TryEnqueue(checkpoint)) await writer.Write(checkpoint, cancellationToken).NoContext();

        return checkpoint;
    }

    /// <summary>
    /// Stores the checkpoints that are still waiting for their batch, and waits for the writes in progress.
    /// A checkpoint that can't be stored is logged, as for any other batch.
    /// </summary>
    public async ValueTask DisposeAsync() {
        _disposed = true;

        foreach (var writer in _writers.Values) {
            await writer.Value.Complete().NoContext();
        }
    }

    // The store is shared by all subscriptions, and each of them has its own checkpoint.
    // Lazy prevents creating a second pipeline for the same checkpoint, which nothing would complete.
    readonly ConcurrentDictionary<string, Lazy<CheckpointWriter>> _writers = new();

    volatile bool _disposed;

    async Task StoreInternal(EventuousCheckpoint checkpoint, bool force, CancellationToken cancellationToken) {
        await Checkpoints.ReplaceOneAsync(
                x => x.Id == checkpoint.Id,
                Checkpoint.FromCheckpoint(checkpoint),
                MongoDefaults.DefaultReplaceOptions,
                cancellationToken
            )
            .NoContext();

        Logger.ConfigureIfNull(checkpoint.Id, loggerFactory);
        Logger.Current.CheckpointStored(this, checkpoint, force);
    }

    void LogFailure(EventuousCheckpoint checkpoint, Exception exception) {
        Logger.ConfigureIfNull(checkpoint.Id, loggerFactory);
        Logger.Current.ErrorLog?.Log(exception, "Unable to store checkpoint {Position}", checkpoint);
    }

    /// <summary>
    /// Writes one checkpoint, in the order its positions were received. Batched and forced writes never overlap,
    /// and a batched position isn't written when a position received after it is already stored.
    /// </summary>
    sealed class CheckpointWriter {
        readonly Func<EventuousCheckpoint, bool, CancellationToken, Task> _store;
        readonly Action<EventuousCheckpoint, Exception>                   _onFailure;
        readonly Task                                                     _completion;
        readonly Subject<ReceivedPosition>                                _subject = new();
        readonly SemaphoreSlim                                            _lock    = new(1, 1);
        readonly Lock                                                     _enqueue = new();

        bool _completed;
        long _lastReceived;
        long _lastStored;

        public CheckpointWriter(
                MongoCheckpointStoreOptions                              options,
                Func<EventuousCheckpoint, bool, CancellationToken, Task> store,
                Action<EventuousCheckpoint, Exception>                   onFailure
            ) {
            _store     = store;
            _onFailure = onFailure;

            var observable = options switch {
                { BatchSize: > 0, BatchIntervalSec: > 0 } => _subject.Buffer(TimeSpan.FromSeconds(options.BatchIntervalSec), options.BatchSize),
                { BatchSize: > 0, BatchIntervalSec: 0 }   => _subject.Buffer(options.BatchSize),
                { BatchSize: 0, BatchIntervalSec: > 0 }   => _subject.Buffer(TimeSpan.FromSeconds(options.BatchIntervalSec)),
                _                                         => _subject.Select(x => new List<ReceivedPosition> { x })
            };

            _completion = observable
                .Where(x => x.Count > 0)
                .Select(x => Observable.FromAsync(ct => WriteBatched(x[^1], ct)))
                .Concat()
                .LastOrDefaultAsync()
                .ToTask();
        }

        /// <summary>Returns false when the writer is completed.</summary>
        public bool TryEnqueue(EventuousCheckpoint checkpoint) {
            // Subject doesn't support concurrent calls, and the last position in a batch must be the last one received
            lock (_enqueue) {
                if (_completed) return false;

                _subject.OnNext(Receive(checkpoint));

                return true;
            }
        }

        public Task Write(EventuousCheckpoint checkpoint, CancellationToken cancellationToken) => Write(Receive(checkpoint), true, cancellationToken);

        public async Task Complete() {
            lock (_enqueue) {
                _completed = true;
                _subject.OnCompleted();
            }

            await _completion.NoContext();

            // Forced writes don't go through the pipeline
            await _lock.WaitAsync().NoContext();
            _lock.Release();
        }

        ReceivedPosition Receive(EventuousCheckpoint checkpoint) => new(checkpoint, Interlocked.Increment(ref _lastReceived));

        async Task WriteBatched(ReceivedPosition position, CancellationToken cancellationToken) {
            try {
                await Write(position, false, cancellationToken).NoContext();
            } catch (Exception e) {
                // Nobody waits for this write. An unhandled exception would end the pipeline, and nothing would be stored after that.
                _onFailure(position.Checkpoint, e);
            }
        }

        async Task Write(ReceivedPosition position, bool force, CancellationToken cancellationToken) {
            await _lock.WaitAsync(cancellationToken).NoContext();

            try {
                if (position.Number < _lastStored) return;

                await _store(position.Checkpoint, force, cancellationToken).NoContext();
                _lastStored = position.Number;
            } finally {
                _lock.Release();
            }
        }

        readonly record struct ReceivedPosition(EventuousCheckpoint Checkpoint, long Number);
    }

    record Checkpoint(string Id, ulong? Position) {
        // The attribute also makes the driver map this property, which it doesn't do for private members by default.
        [BsonIgnoreIfDefault]
        bool IsStartOfStream { get; init; }

        public static Checkpoint FromCheckpoint(EventuousCheckpoint checkpoint)
            => new(checkpoint.Id, checkpoint.Position) { IsStartOfStream = checkpoint.IsStartOfStream };

        public EventuousCheckpoint ToCheckpoint() => new(Id, Position) { IsStartOfStream = IsStartOfStream };
    }
}

/// <summary>
/// MongoDB checkpoint store options.
/// </summary>
[PublicAPI]
public record MongoCheckpointStoreOptions {
    /// <summary>
    /// Collection for checkpoint documents (one per subscription). Default is "checkpoint".
    /// </summary>
    public string CollectionName { get; init; } = "checkpoint";

    /// <summary>
    /// Commit batch size, default is 1. Increase it to improve performance.
    /// </summary>
    public int BatchSize { get; init; } = 1;

    /// <summary>
    /// Commit batch interval in seconds, default is 5. Increase it to improve performance.
    /// </summary>
    public int BatchIntervalSec { get; init; } = 5;
}
