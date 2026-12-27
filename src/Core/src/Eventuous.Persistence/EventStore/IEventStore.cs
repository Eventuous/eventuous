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
    /// Truncate a stream by removing all the events before a given position. The event at that position is kept.
    /// A position after the last event removes every event, but the stream still exists and keeps its version.
    /// </summary>
    /// <remarks>
    /// <para>
    /// To remove every event, use the position right after the last event. With a higher position, KurrentDB also hides events
    /// appended later, until the stream reaches that position. In other stores, repeating the call removes such events.
    /// </para>
    /// <para>
    /// State loaded from a truncated stream only includes the remaining events. When there are none, appending events with the
    /// version of the loaded state fails with a version conflict. Subscriptions miss the removed events they haven't processed yet.
    /// In relational stores, subscriptions to all streams can also pause at the removed positions.
    /// </para>
    /// <para>
    /// Truncation doesn't always erase events: KurrentDB keeps them until a scavenge. A tiered store only truncates its hot store,
    /// so it still returns removed events that are in the archive.
    /// </para>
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
