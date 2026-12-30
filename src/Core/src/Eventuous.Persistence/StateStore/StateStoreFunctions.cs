// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

using static Diagnostics.PersistenceEventSource;

public static class StateStoreFunctions {
    /// <param name="reader">Event reader or event store</param>
    extension(IEventReader reader) {
        /// <summary>
        /// Reads the event stream and folds it into a state object. This function will fail if the stream does not exist.
        /// </summary>
        /// <remarks>
        /// If the state is declared with replay points, reading stops at the newest one. <see cref="FoldedEventStream{T}.Events"/> then start with that event,
        /// so use the state to find out what happened earlier, or <c>LoadFullHistory</c> to get all the events.
        /// Generated snapshots that the state isn't loaded from are skipped, but they count for the version.
        /// </remarks>
        /// <param name="streamName">Name of the stream to read from</param>
        /// <param name="failIfNotFound">When set to false and there's no stream, the function will return an empty instance.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TState">State object type</typeparam>
        /// <returns>Instance of <seealso cref="FoldedEventStream{T}"/> containing events and folded state</returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is read</exception>
        /// <exception cref="StreamNotFound">Thrown if there's no stream and failIfNotFound is true</exception>
        /// <exception cref="EventMappingException">Thrown if a stored event of a declared state cannot be converted</exception>
        /// <exception cref="InvalidOperationException">Thrown if an event of a declared state could not be deserialized</exception>
        public async Task<FoldedEventStream<TState>> LoadState<TState>(
                StreamName        streamName,
                bool              failIfNotFound    = true,
                CancellationToken cancellationToken = default
            ) where TState : State<TState>, new() {
            var target = StreamResolver.ForStream<TState>(null, reader, null, streamName);

            return await reader.Load<TState>(target, failIfNotFound, cancellationToken).NoContext();
        }

        /// <summary>
        /// Reads the event stream declared for the identity type and folds it into a state object.
        /// The reader must be bound to a <see cref="PersistenceCatalog"/> with a stream declaration for the identity type.
        /// </summary>
        /// <remarks>
        /// If the state is declared with replay points, reading stops at the newest one. <see cref="FoldedEventStream{T}.Events"/> then start with that event,
        /// so use the state to find out what happened earlier, or <c>LoadFullHistory</c> to get all the events.
        /// Generated snapshots that the state isn't loaded from are skipped, but they count for the version.
        /// </remarks>
        /// <param name="id">State identity value</param>
        /// <param name="failIfNotFound">When set to false and there's no stream, the function will return an empty instance.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TState">State object type</typeparam>
        /// <typeparam name="TId">State identity type</typeparam>
        /// <returns>Instance of <seealso cref="FoldedEventStream{T}"/> containing events and folded state</returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the state is not declared in a stream of the identity type</exception>
        /// <exception cref="StreamNotFound">Thrown if there's no stream and failIfNotFound is true</exception>
        /// <exception cref="EventMappingException">Thrown if a stored event of a declared state cannot be converted</exception>
        /// <exception cref="InvalidOperationException">Thrown if an event of a declared state could not be deserialized</exception>
        public async Task<FoldedEventStream<TState>> LoadState<TState, TId>(
                TId               id,
                bool              failIfNotFound    = true,
                CancellationToken cancellationToken = default
            )
            where TState : State<TState>, new() where TId : Id {
            var target       = StreamResolver.ForDeclaredId<TState, TId>(null, reader, null, id);
            var foldedStream = await reader.Load<TState>(target, failIfNotFound, cancellationToken).NoContext();

            return foldedStream with { State = foldedStream.State.WithId(id) };
        }

        /// <summary>
        /// Reads the event stream and folds it into a state object. This function will fail if the stream does not exist.
        /// </summary>
        /// <remarks>
        /// If the state is declared with replay points, reading stops at the newest one. <see cref="FoldedEventStream{T}.Events"/> then start with that event,
        /// so use the state to find out what happened earlier, or <c>LoadFullHistory</c> to get all the events.
        /// Generated snapshots that the state isn't loaded from are skipped, but they count for the version.
        /// </remarks>
        /// <param name="id">State identity value</param>
        /// <param name="failIfNotFound">When set to false and there's no stream, the function will return an empty instance.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <param name="streamNameMap">Mapper between identity and stream name</param>
        /// <typeparam name="TState">State object type</typeparam>
        /// <typeparam name="TId">State identity type</typeparam>
        /// <returns>Instance of <seealso cref="FoldedEventStream{T}"/> containing events and folded state</returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is read</exception>
        /// <exception cref="StreamNotFound">Thrown if there's no stream and failIfNotFound is true</exception>
        /// <exception cref="EventMappingException">Thrown if a stored event of a declared state cannot be converted</exception>
        /// <exception cref="InvalidOperationException">Thrown if an event of a declared state could not be deserialized</exception>
        public async Task<FoldedEventStream<TState>> LoadState<TState, TId>(
                StreamNameMap     streamNameMap,
                TId               id,
                bool              failIfNotFound    = true,
                CancellationToken cancellationToken = default
            )
            where TState : State<TState>, new() where TId : Id {
            var target       = StreamResolver.ForId<TState, TId>(null, reader, null, id, streamNameMap, () => streamNameMap.GetStreamName(id));
            var foldedStream = await reader.Load<TState>(target, failIfNotFound, cancellationToken).NoContext();

            return foldedStream with { State = foldedStream.State.WithId(id) };
        }

        /// <summary>
        /// Reads the whole event stream and folds it into a state object, even if the state is declared with replay points.
        /// Generated snapshots are skipped, but they count for the version.
        /// Use it for audits and to check replay points, <c>LoadState</c> is the one for handling commands.
        /// </summary>
        /// <param name="streamName">Name of the stream to read from</param>
        /// <param name="failIfNotFound">When set to false and there's no stream, the function will return an empty instance.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TState">State object type</typeparam>
        /// <returns>Instance of <seealso cref="FoldedEventStream{T}"/> containing all the events and folded state</returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is read</exception>
        /// <exception cref="StreamNotFound">Thrown if there's no stream and failIfNotFound is true</exception>
        /// <exception cref="EventMappingException">Thrown if a stored event of a declared state cannot be converted</exception>
        /// <exception cref="InvalidOperationException">Thrown if an event of a declared state could not be deserialized</exception>
        public async Task<FoldedEventStream<TState>> LoadFullHistory<TState>(
                StreamName        streamName,
                bool              failIfNotFound    = true,
                CancellationToken cancellationToken = default
            ) where TState : State<TState>, new() {
            var target = StreamResolver.ForStream<TState>(null, reader, null, streamName);

            return await reader.LoadAll<TState>(target, failIfNotFound, cancellationToken).NoContext();
        }

        /// <summary>
        /// Reads the whole event stream declared for the identity type and folds it into a state object, even if the state is declared with replay points.
        /// Generated snapshots are skipped, but they count for the version.
        /// The reader must be bound to a <see cref="PersistenceCatalog"/> with a stream declaration for the identity type.
        /// </summary>
        /// <param name="id">State identity value</param>
        /// <param name="failIfNotFound">When set to false and there's no stream, the function will return an empty instance.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TState">State object type</typeparam>
        /// <typeparam name="TId">State identity type</typeparam>
        /// <returns>Instance of <seealso cref="FoldedEventStream{T}"/> containing all the events and folded state</returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the state is not declared in a stream of the identity type</exception>
        /// <exception cref="StreamNotFound">Thrown if there's no stream and failIfNotFound is true</exception>
        /// <exception cref="EventMappingException">Thrown if a stored event of a declared state cannot be converted</exception>
        /// <exception cref="InvalidOperationException">Thrown if an event of a declared state could not be deserialized</exception>
        public async Task<FoldedEventStream<TState>> LoadFullHistory<TState, TId>(
                TId               id,
                bool              failIfNotFound    = true,
                CancellationToken cancellationToken = default
            )
            where TState : State<TState>, new() where TId : Id {
            var target       = StreamResolver.ForDeclaredId<TState, TId>(null, reader, null, id);
            var foldedStream = await reader.LoadAll<TState>(target, failIfNotFound, cancellationToken).NoContext();

            return foldedStream with { State = foldedStream.State.WithId(id) };
        }
    }

    internal static Task<FoldedEventStream<TState>> Load<TState>(
            this IEventReader reader,
            PersistenceTarget target,
            bool              failIfNotFound,
            CancellationToken cancellationToken
        ) where TState : State<TState>, new()
        => Fold<TState>(target, failIfNotFound, TypedPersistence.Load(reader, target, failIfNotFound, cancellationToken));

    static Task<FoldedEventStream<TState>> LoadAll<TState>(
            this IEventReader reader,
            PersistenceTarget target,
            bool              failIfNotFound,
            CancellationToken cancellationToken
        ) where TState : State<TState>, new()
        => Fold<TState>(target, failIfNotFound, TypedPersistence.LoadAll(reader, target, failIfNotFound, cancellationToken));

    static async Task<FoldedEventStream<TState>> Fold<TState>(PersistenceTarget target, bool failIfNotFound, Task<LoadedEvents> load)
        where TState : State<TState>, new() {
        try {
            var (version, _, sinceReplayPoint, events) = await load.NoContext();

            return new(target.Stream, version, events) { Origin = new(target, version, sinceReplayPoint) };
        } catch (StreamNotFound) when (!failIfNotFound) {
            return new(target.Stream, ExpectedStreamVersion.NoStream, []);
        } catch (Exception e) {
            Log.UnableToLoadStream(target.Stream, e);

            throw;
        }
    }

    internal static TState WithId<TState, TId>(this TState state, TId id) where TState : State<TState>, new() where TId : Id {
        if (state is State<TState, TId> stateWithId) {
            stateWithId.Id = id;
        }

        return state;
    }
}
