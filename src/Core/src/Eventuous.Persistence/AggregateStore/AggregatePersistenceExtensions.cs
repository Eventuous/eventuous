// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

using System.Diagnostics.CodeAnalysis;
using static Diagnostics.PersistenceEventSource;

[PublicAPI]
public static class AggregatePersistenceExtensions {
    /// <param name="eventWriter">Event writer or event store</param>
    extension(IEventWriter eventWriter) {
        /// <summary>
        /// Store aggregate changes to the event store
        /// </summary>
        /// <remarks>
        /// If the state is declared with a snapshot, and one is due, it's stored in the same append. The position and the next expected version
        /// in the result are then those of the snapshot.
        /// </remarks>
        /// <param name="streamName">Stream name for the aggregate</param>
        /// <param name="aggregate">Aggregate instance</param>
        /// <param name="amendEvent">Optional: function to add extra information to the event before it gets stored.
        /// For a state declared with a stream or only with an event map, it can change only the event ID and metadata, not the payload.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TAggregate">Aggregate type</typeparam>
        /// <typeparam name="TState">Aggregate state type</typeparam>
        /// <returns>Append event result</returns>
        /// <exception cref="OptimisticConcurrencyException{T, TState}">Gets thrown if the expected stream version mismatches with the given original stream version</exception>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is written</exception>
        /// <exception cref="EventMappingException">Thrown if an event of a declared state cannot be converted to its stored contract, nothing is written</exception>
        /// <exception cref="InvalidOperationException">Thrown if <paramref name="amendEvent"/> changed the payload of an event of a declared state,
        /// or if an event has a type used for snapshots in the same store, nothing is written</exception>
        public async Task<AppendEventsResult> StoreAggregate<TAggregate, TState>(
                StreamName        streamName,
                TAggregate        aggregate,
                AmendEvent?       amendEvent        = null,
                CancellationToken cancellationToken = default
            ) where TAggregate : Aggregate<TState> where TState : State<TState>, new() {
            Ensure.NotNull(aggregate);

            var target = StreamResolver.ForStream<TState>(null, null, eventWriter, streamName);

            try {
                return await eventWriter.StoreChanges(target, aggregate, amendEvent, cancellationToken).NoContext();
            } catch (OptimisticConcurrencyException e) {
                Log.UnableToStoreAggregate<TAggregate, TState>(streamName, e);

                throw e.InnerException is null ? new OptimisticConcurrencyException<TAggregate, TState>(streamName, e) : new(streamName, e.InnerException);
            }
        }

        /// <summary>
        /// Store aggregate changes to the event store
        /// </summary>
        /// <remarks>
        /// If the state is declared with a snapshot, and one is due, it's stored in the same append. The position and the next expected version
        /// in the result are then those of the snapshot.
        /// </remarks>
        /// <param name="aggregate">Aggregate instance</param>
        /// <param name="id">Aggregate identity</param>
        /// <param name="streamNameMap">Optional: stream name map</param>
        /// <param name="amendEvent">Optional: function to add extra information to the event before it gets stored.
        /// For a state declared with a stream or only with an event map, it can change only the event ID and metadata, not the payload.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TAggregate">Aggregate type</typeparam>
        /// <typeparam name="TState">Aggregate state type</typeparam>
        /// <typeparam name="TId">Aggregate identity type</typeparam>
        /// <returns>Append event result</returns>
        /// <exception cref="OptimisticConcurrencyException{T, TState}">Gets thrown if the expected stream version mismatches with the given original stream version</exception>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is written</exception>
        /// <exception cref="EventMappingException">Thrown if an event of a declared state cannot be converted to its stored contract, nothing is written</exception>
        /// <exception cref="InvalidOperationException">Thrown if the given ID is not the ID of the aggregate state, or if <paramref name="amendEvent"/> changed the payload of an event of a declared state,
        /// or if an event has a type used for snapshots in the same store, nothing is written</exception>
        public Task<AppendEventsResult> StoreAggregate<TAggregate, TState, TId>(
                TAggregate        aggregate,
                TId               id,
                StreamNameMap?    streamNameMap     = null,
                AmendEvent?       amendEvent        = null,
                CancellationToken cancellationToken = default
            ) where TAggregate : Aggregate<TState> where TState : State<TState>, new() where TId : Id {
            Ensure.NotNull(aggregate);

            if (aggregate.State is State<TState, TId> stateWithId && stateWithId.Id != id) {
                throw new InvalidOperationException($"Provided aggregate id {id} doesn't match an existing aggregate id {stateWithId.Id}");
            }

            var target = StreamResolver.ForId<TState, TId>(null, null, eventWriter, id, streamNameMap, () => GetLegacyName<TAggregate, TState, TId>(id, streamNameMap));

            return eventWriter.StoreChanges(target, aggregate, amendEvent, cancellationToken);
        }

        /// <summary>
        /// Store aggregate changes to the event store
        /// </summary>
        /// <remarks>
        /// If the state is declared with a snapshot, and one is due, it's stored in the same append. The position and the next expected version
        /// in the result are then those of the snapshot.
        /// </remarks>
        /// <param name="aggregate">Aggregate instance</param>
        /// <param name="streamNameMap">Optional: stream name map</param>
        /// <param name="amendEvent">Optional: function to add extra information to the event before it gets stored.
        /// For a state declared with a stream or only with an event map, it can change only the event ID and metadata, not the payload.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TAggregate">Aggregate type</typeparam>
        /// <typeparam name="TState">Aggregate state type</typeparam>
        /// <typeparam name="TId">Aggregate identity type</typeparam>
        /// <returns>Append event result</returns>
        /// <exception cref="OptimisticConcurrencyException{T, TState}">Gets thrown if the expected stream version mismatches with the given original stream version</exception>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is written</exception>
        /// <exception cref="EventMappingException">Thrown if an event of a declared state cannot be converted to its stored contract, nothing is written</exception>
        /// <exception cref="InvalidOperationException">Thrown if <paramref name="amendEvent"/> changed the payload of an event of a declared state,
        /// or if an event has a type used for snapshots in the same store, nothing is written</exception>
        public Task<AppendEventsResult> StoreAggregate<TAggregate, TState, TId>(
                TAggregate        aggregate,
                StreamNameMap?    streamNameMap     = null,
                AmendEvent?       amendEvent        = null,
                CancellationToken cancellationToken = default
            ) where TAggregate : Aggregate<TState> where TState : State<TState, TId>, new() where TId : Id {
            Ensure.NotNull(aggregate);

            var id     = aggregate.State.Id;
            var target = StreamResolver.ForId<TState, TId>(null, null, eventWriter, id, streamNameMap, () => GetLegacyName<TAggregate, TState, TId>(id, streamNameMap));

            return eventWriter.StoreChanges(target, aggregate, amendEvent, cancellationToken);
        }
    }

    /// <param name="eventReader">Event reader or store</param>
    extension(IEventReader eventReader) {
        /// <summary>
        /// Loads aggregate from event store
        /// </summary>
        /// <remarks>
        /// If the state is declared with replay points, reading stops at the newest one. <see cref="Aggregate{T}.Original"/> events then start with that event,
        /// so use the state to find out what happened earlier, or <c>LoadFullHistory</c> to get all the events.
        /// Generated snapshots that the state isn't loaded from are skipped, but they count for the version.
        /// </remarks>
        /// <param name="streamName">Name of the aggregate stream</param>
        /// <param name="failIfNotFound">Either fail if the stream is not found, default is false</param>
        /// <param name="factoryRegistry">Optional: aggregate factory registry. Default instance will be used if the argument isn't provided.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TAggregate">Aggregate type</typeparam>
        /// <typeparam name="TState">Aggregate state type</typeparam>
        /// <returns>Aggregate instance</returns>
        /// <exception cref="AggregateNotFoundException{T,TState}">If failIfNotFound set to true, this exception is thrown if there's no stream</exception>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is read</exception>
        /// <exception cref="EventMappingException">Thrown if a stored event of a declared state cannot be converted</exception>
        /// <exception cref="InvalidOperationException">Thrown if an event of a declared state could not be deserialized</exception>
        public async Task<TAggregate> LoadAggregate<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TAggregate, TState>(
                StreamName                streamName,
                bool                      failIfNotFound    = true,
                AggregateFactoryRegistry? factoryRegistry   = null,
                CancellationToken         cancellationToken = default
            )
            where TAggregate : Aggregate<TState> where TState : State<TState>, new() {
            var target = StreamResolver.ForStream<TState>(null, eventReader, null, streamName);

            return await eventReader.Load<TAggregate, TState>(target, failIfNotFound, factoryRegistry, cancellationToken).NoContext();
        }

        /// <summary>
        /// Loads aggregate from event store
        /// </summary>
        /// <remarks>
        /// If the state is declared with replay points, reading stops at the newest one. <see cref="Aggregate{T}.Original"/> events then start with that event,
        /// so use the state to find out what happened earlier, or <c>LoadFullHistory</c> to get all the events.
        /// Generated snapshots that the state isn't loaded from are skipped, but they count for the version.
        /// </remarks>
        /// <param name="aggregateId">Aggregate identity</param>
        /// <param name="streamNameMap">Optional: stream name map. Default instance is used when argument isn't provided.</param>
        /// <param name="failIfNotFound">Either fail if the stream is not found, default is false</param>
        /// <param name="factoryRegistry">Optional: aggregate factory registry. Default instance will be used if the argument isn't provided.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TAggregate">Aggregate type</typeparam>
        /// <typeparam name="TState">Aggregate state type</typeparam>
        /// <typeparam name="TId">Aggregate identity type</typeparam>
        /// <returns>Aggregate instance</returns>
        /// <exception cref="AggregateNotFoundException{T,TState}">If failIfNotFound set to true, this exception is thrown if there's no stream</exception>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the store cannot be used for the state or the stream, nothing is read</exception>
        /// <exception cref="EventMappingException">Thrown if a stored event of a declared state cannot be converted</exception>
        /// <exception cref="InvalidOperationException">Thrown if an event of a declared state could not be deserialized</exception>
        public async Task<TAggregate> LoadAggregate<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TAggregate, TState, TId>(
                TId                       aggregateId,
                StreamNameMap?            streamNameMap     = null,
                bool                      failIfNotFound    = true,
                AggregateFactoryRegistry? factoryRegistry   = null,
                CancellationToken         cancellationToken = default
            )
            where TAggregate : Aggregate<TState> where TState : State<TState>, new() where TId : Id {
            var target = StreamResolver.ForId<TState, TId>(
                null,
                eventReader,
                null,
                aggregateId,
                streamNameMap,
                () => GetLegacyName<TAggregate, TState, TId>(aggregateId, streamNameMap)
            );
            var aggregate = await eventReader.Load<TAggregate, TState>(target, failIfNotFound, factoryRegistry, cancellationToken).NoContext();

            return aggregate.WithId<TAggregate, TState, TId>(aggregateId);
        }
    }

    internal static StreamName GetLegacyName<TAggregate, TState, TId>(TId id, StreamNameMap? streamNameMap)
        where TAggregate : Aggregate<TState> where TState : State<TState>, new() where TId : Id
        => streamNameMap?.GetStreamName<TAggregate, TState, TId>(id) ?? StreamNameFactory.For<TAggregate, TState, TId>(id);

    // Asynchronous, so that a failure of the amendment function is returned as a failed task
    static async Task<AppendEventsResult> StoreChanges<TState>(
            this IEventWriter eventWriter,
            PersistenceTarget target,
            Aggregate<TState> aggregate,
            AmendEvent?       amendEvent,
            CancellationToken cancellationToken
        ) where TState : State<TState>, new() {
        NewStreamEvent[] events = [.. aggregate.Changes.Select(ToStreamEvent)];

        return await TypedPersistence.Commit(
                eventWriter,
                target,
                target.Stream,
                new(aggregate.OriginalVersion),
                aggregate.Changes,
                events,
                aggregate.GetSnapshotSource(target),
                cancellationToken
            )
            .NoContext();

        NewStreamEvent ToStreamEvent(object evt) {
            var streamEvent = new NewStreamEvent(Guid.NewGuid(), evt, new());

            return amendEvent?.Invoke(streamEvent) ?? streamEvent;
        }
    }

    /// <summary>
    /// Gets the state to create a snapshot from, or null if the state can be something else than the result of applying all the events.
    /// </summary>
    internal static SnapshotSource? GetSnapshotSource<TState>(this Aggregate<TState> aggregate, PersistenceTarget target) where TState : State<TState>, new()
        => aggregate.StateMatchesChanges ? new(aggregate.Origin as LoadOrigin ?? LoadOrigin.New(target), aggregate.State) : null;

    internal static async Task<TAggregate> Load<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TAggregate, TState>(
            this IEventReader         eventReader,
            PersistenceTarget         target,
            bool                      failIfNotFound,
            AggregateFactoryRegistry? factoryRegistry,
            CancellationToken         cancellationToken
        )
        where TAggregate : Aggregate<TState> where TState : State<TState>, new() {
        var aggregate = (factoryRegistry ?? AggregateFactoryRegistry.Instance).CreateInstance<TAggregate, TState>();

        try {
            var (version, _, sinceReplayPoint, events) = await TypedPersistence.Load(eventReader, target, failIfNotFound, cancellationToken).NoContext();
            if (version == ExpectedStreamVersion.NoStream) return aggregate;
            aggregate.Restore(version.Value, events, new LoadOrigin(target, version, sinceReplayPoint));
        } catch (StreamNotFound) when (!failIfNotFound) {
            return aggregate;
        } catch (Exception e) {
            Log.UnableToLoadAggregate<TAggregate, TState>(target.Stream, e);

            throw e is StreamNotFound ? new AggregateNotFoundException<TAggregate, TState>(target.Stream, e) : e;
        }

        return aggregate;
    }
}
