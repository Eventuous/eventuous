// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Event Store is a place where events are stored. It is used by <see cref="AggregateStore"/> and
/// <seealso cref="StateStore"/>
/// </summary>
public interface IEventStore : IEventReader, IEventWriter {
    /// <summary>
    /// Checks if a given stream exists in the store
    /// </summary>
    /// <param name="stream">Stream name</param>
    /// <param name="cancellationToken"></param>
    /// <returns>True of stream exists</returns>
    Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken = default);

    /// <summary>
    /// Truncate a stream by deleting all the events before a given position. The event at that position is kept.
    /// A position after the last event deletes every event, but the stream still exists and keeps its version.
    /// </summary>
    /// <remarks>
    /// When every event is deleted, the state can't be loaded from this store, and commands for that stream fail with a version conflict.
    /// Subscriptions that haven't processed the deleted events yet will miss them. In relational stores, subscriptions to all streams
    /// can also pause at the deleted positions. A tiered store only truncates its hot store, so archived events can still be read.
    /// </remarks>
    /// <param name="stream">Stream name</param>
    /// <param name="truncatePosition">Position of the first event to keep</param>
    /// <param name="expectedVersion">Expected stream version (could be Any)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns></returns>
    Task TruncateStream(StreamName stream, StreamTruncatePosition truncatePosition, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken = default);

    /// <summary>
    /// Delete a stream
    /// </summary>
    /// <param name="stream">Stream name</param>
    /// <param name="expectedVersion">Expected stream version (could be Any)</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns></returns>
    Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken = default);
}
