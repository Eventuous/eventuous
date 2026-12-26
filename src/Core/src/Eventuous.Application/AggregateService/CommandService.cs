// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Persistence;

namespace Eventuous;

using static Diagnostics.ApplicationEventSource;

/// <summary>
/// Command service base class. A derived class should be scoped to handle commands for one aggregate type only.
/// </summary>
/// <remarks>
/// The service uses the <see cref="PersistenceCatalog"/> of the given reader and writer if they are bound to it.
/// The constructor throws <see cref="PersistenceConfigurationException"/> if they are bound to different catalogs,
/// or if the given <see cref="StreamNameMap"/> has a rule for an identity type that has a stream declaration.
/// </remarks>
/// <typeparam name="TAggregate">The aggregate type</typeparam>
/// <typeparam name="TState">The aggregate state type</typeparam>
/// <typeparam name="TId">The aggregate identity type</typeparam>
[PublicAPI]
public abstract partial class CommandService<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TAggregate, TState, TId>(
        IEventReader?             reader,
        IEventWriter?             writer,
        AggregateFactoryRegistry? factoryRegistry = null,
        StreamNameMap?            streamNameMap   = null,
        ITypeMapper?              typeMap         = null,
        AmendEvent?               amendEvent      = null
    )
    : ICommandService<TAggregate, TState, TId>, IPersistenceAware
    where TAggregate : Aggregate<TState>
    where TState : State<TState>, new()
    where TId : Id {
    protected CommandService(
            IEventStore?              store,
            AggregateFactoryRegistry? factoryRegistry = null,
            StreamNameMap?            streamNameMap   = null,
            ITypeMapper?              typeMap         = null,
            AmendEvent?               amendEvent      = null
        ) : this(store, store, factoryRegistry, streamNameMap, typeMap, amendEvent) { }

    [PublicAPI]
    protected IEventReader? Reader { get; } = reader;
    [PublicAPI]
    protected IEventWriter? Writer { get; } = writer;

    readonly HandlersMap<TAggregate, TState, TId> _handlers        = new();
    readonly AggregateFactoryRegistry             _factoryRegistry = factoryRegistry ?? AggregateFactoryRegistry.Instance;
    readonly StreamNameMap                        _streamNameMap   = streamNameMap   ?? new StreamNameMap();
    readonly ITypeMapper                          _typeMap         = typeMap         ?? TypeMap.Instance;

    PersistenceCatalog? _catalog = CaptureCatalog(reader, writer, streamNameMap);

    /// <summary>
    /// Returns the command handler builder for the specified command type.
    /// </summary>
    /// <typeparam name="TCommand">Command type</typeparam>
    /// <returns></returns>
    protected IDefineExpectedState<TCommand, TAggregate, TState, TId> On<TCommand>() where TCommand : class
        => new CommandHandlerBuilder<TCommand, TAggregate, TState, TId>(this, Reader, Writer);

    /// <summary>
    /// The command handler. Call this function from your edge (API).
    /// </summary>
    /// <param name="command">Command to execute</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns><see cref="Result{TState}"/> of the execution. It's an error result when the command handler throws, when the expected
    /// stream doesn't exist, or when the stream version doesn't match the expected version.</returns>
    /// <exception cref="Exceptions.CommandHandlerNotFound{TCommand}">Thrown when there's no handler registered for the command type</exception>
    /// <exception cref="ArgumentNullException">Thrown if the handler doesn't resolve a reader or a writer, and the service has no default one</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled, also when the command handler throws it</exception>
    /// <remarks>Any other failure to load or store events is thrown as is. Examples are an unavailable event store, an unknown event type,
    /// an invalid persistence declaration, or an event that can't be converted to or from its stored contract.</remarks>
    public async Task<Result<TState>> Handle<TCommand>(TCommand command, CancellationToken cancellationToken) where TCommand : class {
        if (!_handlers.TryGet<TCommand>(out var registeredHandler)) {
            Log.CommandHandlerNotFound<TCommand>();

            throw new Exceptions.CommandHandlerNotFound<TCommand>();
        }

        var aggregateId = await registeredHandler.GetId(command, cancellationToken).NoContext();
        var (resolvedReader, resolvedWriter) = registeredHandler.ResolveEndpoints(command);

        var target = StreamResolver.ForId<TState, TId>(
                _catalog,
                resolvedReader,
                resolvedWriter,
                aggregateId,
                _streamNameMap,
                () => _streamNameMap.GetStreamName<TAggregate, TState, TId>(aggregateId)
            )
            .RequireEndpoints(resolvedReader, resolvedWriter);

        TAggregate? aggregate;

        try {
            aggregate = registeredHandler.ExpectedState switch {
                ExpectedState.Any      => await Load(resolvedReader, target, false).NoContext(),
                ExpectedState.Existing => await Load(resolvedReader, target, true).NoContext(),
                ExpectedState.New      => _factoryRegistry.CreateInstance<TAggregate, TState>(),
                ExpectedState.Unknown  => null,
                _                      => throw new ArgumentOutOfRangeException(null, "Unknown expected state")
            };
        } catch (Exception e) when (e.IsExpectedStoreOutcome()) {
            return Error(e);
        }

        aggregate?.WithId<TAggregate, TState, TId>(aggregateId);

        TAggregate result;

        try {
            result = await registeredHandler.Handler(aggregate!, command, cancellationToken).NoContext();
        } catch (Exception e) when (e is not OperationCanceledException) {
            return Error(e);
        }

        // Zero in the global position would mean nothing, so the receiver needs to check the Changes.Length
        if (result.Changes.Count == 0) return Result<TState>.FromSuccess(result.State, [], 0);

        var proposed = new ProposedAppend(target.Stream, new(result.OriginalVersion), [.. result.Changes.Select(x => new ProposedEvent(x, new()))]);
        var final    = registeredHandler.AmendAppend?.Invoke(proposed, command) ?? proposed;
        var events   = final.Events.Select(ToStreamEvent).ToArray();
        var changes  = result.Changes.Select(x => Change.FromEvent(x, _typeMap)).ToArray();

        AppendEventsResult storeResult;

        try {
            storeResult = await TypedPersistence.Commit(
                    resolvedWriter,
                    target,
                    final.StreamName,
                    final.ExpectedVersion,
                    result.Changes,
                    events,
                    cancellationToken
                )
                .NoContext();
        } catch (Exception e) when (e.IsExpectedStoreOutcome()) {
            return Error(e);
        }

        Log.CommandHandled<TCommand>();

        return Result<TState>.FromSuccess(result.State, changes, storeResult.GlobalPosition);

        static Result<TState> Error(Exception e) {
            Log.ErrorHandlingCommand<TCommand>(e);

            return Result<TState>.FromError(e, $"Error handling command {typeof(TCommand).Name}");
        }

        Task<TAggregate> Load(IEventReader eventReader, PersistenceTarget target, bool failIfNotFound)
            => eventReader.Load<TAggregate, TState>(target, failIfNotFound, _factoryRegistry, cancellationToken);

        NewStreamEvent ToStreamEvent(ProposedEvent proposedEvent) {
            var streamEvent = new NewStreamEvent(Guid.NewGuid(), proposedEvent.Data, proposedEvent.Metadata);
            var evt         = registeredHandler.AmendEvent?.Invoke(streamEvent, command) ?? streamEvent;

            return amendEvent?.Invoke(evt) ?? evt;
        }
    }

    /// <summary>
    /// Supplies the persistence catalog. Call it from the constructor when only handlers resolve bound stores, so there is no bound default store.
    /// Supplying the same catalog again has no effect.
    /// </summary>
    /// <param name="catalog">Persistence catalog</param>
    /// <exception cref="PersistenceConfigurationException">Thrown if the service already uses another catalog,
    /// or if its <see cref="StreamNameMap"/> has a rule for an identity type that has a stream declaration</exception>
    protected void UsePersistence(PersistenceCatalog catalog) {
        ArgumentNullException.ThrowIfNull(catalog);
        catalog.RejectOtherCatalog(_catalog, GetType());
        catalog.RejectLegacyMap(_streamNameMap);
        _catalog = catalog;
    }

    void IPersistenceAware.Bind(PersistenceCatalog catalog) => UsePersistence(catalog);

    static PersistenceCatalog? CaptureCatalog(IEventReader? reader, IEventWriter? writer, StreamNameMap? streamNameMap) {
        var catalog = StreamResolver.GetCatalog(null, reader, writer);
        if (streamNameMap != null) catalog?.RejectLegacyMap(streamNameMap);

        return catalog;
    }

    internal void AddHandler<TCommand>(RegisteredHandler<TAggregate, TState, TId> handler) where TCommand : class
        => _handlers.AddHandler<TCommand>(handler);
}
