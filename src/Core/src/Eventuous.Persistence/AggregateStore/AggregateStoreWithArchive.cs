// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.


namespace Eventuous;

[Obsolete("Use TieredEventStore instead")]
public class AggregateStore<TReader>(
        IEventStore               eventStore,
        TReader                   archiveReader,
        AmendEvent?               amendEvent      = null,
        AggregateFactoryRegistry? factoryRegistry = null
    ) : IAggregateStore, IHaveEndpoints where TReader : class, IEventReader {
    readonly AggregateFactoryRegistry _factoryRegistry  = factoryRegistry ?? AggregateFactoryRegistry.Instance;
    readonly IEventStore              _tieredEventStore = Combine(eventStore, archiveReader);

    IEventReader IHaveEndpoints.Reader => _tieredEventStore;

    IEventWriter IHaveEndpoints.Writer => eventStore;

    /// <inheritdoc/>
    public Task<AppendEventsResult> Store<TAggregate, TState>(StreamName streamName, TAggregate aggregate, CancellationToken cancellationToken)
        where TAggregate : Aggregate<TState> where TState : State<TState>, new()
        => eventStore.StoreAggregate<TAggregate, TState>(streamName, aggregate, amendEvent, cancellationToken);

    /// <inheritdoc/>
    public Task<TAggregate> Load<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TAggregate, TState>(StreamName streamName, CancellationToken cancellationToken)
        where TAggregate : Aggregate<TState> where TState : State<TState>, new()
        => _tieredEventStore.LoadAggregate<TAggregate, TState>(streamName, true, _factoryRegistry, cancellationToken);

    /// <inheritdoc/>
    public Task<TAggregate> LoadOrNew<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TAggregate, TState>(StreamName streamName, CancellationToken cancellationToken)
        where TAggregate : Aggregate<TState> where TState : State<TState>, new()
        => _tieredEventStore.LoadAggregate<TAggregate, TState>(streamName, false, _factoryRegistry, cancellationToken);

    // The tiered store must keep the binding of the hot store, otherwise it would load stored contracts without converting them.
    // Binding the archive reader fails if it already has another binding.
    // With only the archive bound, the hot store would get unconverted events.
    static IEventStore Combine(IEventStore hotStore, TReader archive) {
        if (hotStore is IPersistenceBound bound) {
            return new TieredEventStore(hotStore, archive.WithPersistence(bound.Catalog, bound.Entry.Key)).WithPersistence(bound.Catalog, bound.Entry.Key);
        }

        if (PersistenceBindingExtensions.FindBindings(archive).FirstOrDefault() is { } archiveBinding) {
            throw new PersistenceConfigurationException(
                $"The archive reader is bound to {archiveBinding.Entry.DisplayName}, but the hot store {hotStore.GetType().Name} is not bound. "
              + $"Bind the hot store to the same store using {nameof(PersistenceBindingExtensions.WithPersistence)}"
            );
        }

        return new TieredEventStore(hotStore, archive);
    }
}
