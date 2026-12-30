// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

[PublicAPI]
public static class AggregateStoreExtensions {
    /// <param name="store">Aggregate store instance</param>
    extension(IAggregateStore store) {
        /// <summary>
        /// Loads an aggregate by its ID, assigns the State.Id property
        /// </summary>
        /// <param name="streamNameMap">Stream name map</param>
        /// <param name="id">Aggregate id</param>
        /// <param name="cancellationToken"></param>
        /// <typeparam name="T">Aggregate type</typeparam>
        /// <typeparam name="TState">State type</typeparam>
        /// <typeparam name="TId">Aggregate id type</typeparam>
        /// <returns></returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the underlying store cannot be applied,
        /// or if the map has a rule for an identity type that has a stream declaration</exception>
        [Obsolete("Use IEventReader.LoadAggregates instead.")]
        public async Task<T> Load
            <[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] T, TState, TId>(StreamNameMap streamNameMap, TId id, CancellationToken cancellationToken)
            where T : Aggregate<TState> where TId : Id where TState : State<TState>, new() {
            var aggregate = await store.Load<T, TState>(store.GetStreamName<T, TState, TId>(id, streamNameMap), cancellationToken).NoContext();

            return aggregate.WithId<T, TState, TId>(id);
        }

        /// <summary>
        /// Loads an aggregate by its ID, assigns the State.Id property.
        /// If the aggregate stream is not found, returns a new aggregate instance
        /// </summary>
        /// <param name="streamNameMap">Stream name map</param>
        /// <param name="id">Aggregate id</param>
        /// <param name="cancellationToken"></param>
        /// <typeparam name="TAggregate">Aggregate type</typeparam>
        /// <typeparam name="TState">State type</typeparam>
        /// <typeparam name="TId">Aggregate id type</typeparam>
        /// <returns></returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the declarations of the underlying store cannot be applied,
        /// or if the map has a rule for an identity type that has a stream declaration</exception>
        [Obsolete("Use IEventReader.LoadAggregates instead.")]
        public async Task<TAggregate> LoadOrNew<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TAggregate, TState, TId>(
                StreamNameMap     streamNameMap,
                TId               id,
                CancellationToken cancellationToken
            )
            where TAggregate : Aggregate<TState> where TId : Id where TState : State<TState>, new() {
            var aggregate = await store.LoadOrNew<TAggregate, TState>(store.GetStreamName<TAggregate, TState, TId>(id, streamNameMap), cancellationToken).NoContext();

            return aggregate.WithId<TAggregate, TState, TId>(id);
        }
    }

    /// <summary>
    /// Gets the declared stream name if the endpoints of the aggregate store are known, otherwise the name is always the legacy one.
    /// </summary>
    internal static StreamName GetStreamName<TAggregate, TState, TId>(this IAggregateStore store, TId id, StreamNameMap? streamNameMap = null)
        where TAggregate : Aggregate<TState> where TState : State<TState>, new() where TId : Id {
        return store is IHaveEndpoints endpoints
            ? StreamResolver.ForId<TState, TId>(null, endpoints.Reader, endpoints.Writer, id, streamNameMap, GetLegacyName).Stream
            : GetLegacyName();

        StreamName GetLegacyName() => AggregatePersistenceExtensions.GetLegacyName<TAggregate, TState, TId>(id, streamNameMap);
    }

    internal static TAggregate WithId<TAggregate, TState, TId>(this TAggregate aggregate, TId id)
        where TAggregate : Aggregate<TState>
        where TState : State<TState>, new()
        where TId : Id {
        if (aggregate.State is State<TState, TId> stateWithId) {
            stateWithId.Id = id;
        }

        return aggregate;
    }
}

/// <summary>
/// Aggregate store that exposes its reader and writer, so declarations can be found by ID.
/// </summary>
interface IHaveEndpoints {
    IEventReader Reader { get; }

    IEventWriter Writer { get; }
}
