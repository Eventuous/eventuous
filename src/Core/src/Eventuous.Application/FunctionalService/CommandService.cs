// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Persistence;

namespace Eventuous;

using static Diagnostics.ApplicationEventSource;

[Obsolete("Use CommandService<TState>")]
[PublicAPI]
public abstract class FunctionalCommandService<TState>(IEventReader reader, IEventWriter writer, ITypeMapper? typeMap = null, AmendEvent? amendEvent = null)
    : CommandService<TState>(reader, writer, typeMap, amendEvent) where TState : State<TState>, new() {
    protected FunctionalCommandService(IEventStore store, ITypeMapper? typeMap = null, AmendEvent? amendEvent = null)
        : this(store, store, typeMap, amendEvent) { }

    [Obsolete("Use On<TCommand>().InState(ExpectedState.New).GetStream(...).Act(...) instead")]
    protected void OnNew<TCommand>(Func<TCommand, StreamName> getStreamName, Func<TCommand, NewEvents> action) where TCommand : class
        => On<TCommand>().InState(ExpectedState.New).GetStream(getStreamName).Act(action);

    [Obsolete("Use On<TCommand>().InState(ExpectedState.Existing).GetStream(...).Act(...) instead")]
    protected void OnExisting<TCommand>(Func<TCommand, StreamName> getStreamName, Func<TState, object[], TCommand, NewEvents> action)
        where TCommand : class
        => On<TCommand>().InState(ExpectedState.Existing).GetStream(getStreamName).Act(action);

    [Obsolete("Use On<TCommand>().InState(ExpectedState.Any).GetStream(...).Act(...) instead")]
    protected void OnAny<TCommand>(Func<TCommand, StreamName> getStreamName, Func<TState, object[], TCommand, NewEvents> action)
        where TCommand : class
        => On<TCommand>().InState(ExpectedState.Any).GetStream(getStreamName).Act(action);
}

/// <summary>
/// Base class for a functional command service for a given <seealso cref="State{T}"/> type.
/// Add your command handlers to the service using <see cref="On{TCommand}"/>.
/// </summary>
/// <remarks>
/// The service uses the <see cref="PersistenceCatalog"/> of the given reader and writer if they are bound to it.
/// The constructor throws <see cref="PersistenceConfigurationException"/> if they are bound to different catalogs.
/// </remarks>
/// <param name="reader">Event reader or event store</param>
/// <param name="writer">Event writer or event store</param>
/// <param name="typeMap"><seealso cref="ITypeMapper"/> instance or null to use the default type mapper</param>
/// <param name="amendEvent">Optional function to add extra information to the event before it gets stored</param>
/// <typeparam name="TState">State object type</typeparam>
public abstract class CommandService<TState>(IEventReader reader, IEventWriter writer, ITypeMapper? typeMap = null, AmendEvent? amendEvent = null)
    : ICommandService<TState>, IPersistenceAware where TState : State<TState>, new() {
    readonly ITypeMapper         _typeMap  = typeMap ?? TypeMap.Instance;
    readonly HandlersMap<TState> _handlers = new();

    PersistenceCatalog? _catalog = StreamResolver.GetCatalog(null, reader, writer);

    /// <summary>
    /// Alternative constructor for the functional command service, which uses an <seealso cref="IEventStore"/> instance for both reading and writing.
    /// </summary>
    /// <param name="store">Event store</param>
    /// <param name="typeMap"><seealso cref="ITypeMapper"/> instance or null to use the default type mapper</param>
    /// <param name="amendEvent">Optional function to add extra information to the event before it gets stored</param>
    // ReSharper disable once UnusedMember.Global
    protected CommandService(IEventStore store, ITypeMapper? typeMap = null, AmendEvent? amendEvent = null) : this(store, store, typeMap, amendEvent) { }

    /// <summary>
    /// Returns the command handler builder for the specified command type.
    /// </summary>
    /// <typeparam name="TCommand">Command type</typeparam>
    /// <returns></returns>
    protected IDefineExpectedState<TCommand, TState> On<TCommand>() where TCommand : class => new CommandHandlerBuilder<TCommand, TState>(this, reader, writer);

    /// <summary>
    /// Function to handle a command and return the resulting state and changes.
    /// </summary>
    /// <param name="command">Command to handle</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <typeparam name="TCommand">Command type</typeparam>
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

        var source = await registeredHandler.GetStream(command, cancellationToken).NoContext();
        var (resolvedReader, resolvedWriter) = registeredHandler.ResolveEndpoints(command);

        var target = source.Resolve(_catalog, resolvedReader, resolvedWriter).RequireEndpoints(resolvedReader, resolvedWriter);

        FoldedEventStream<TState> loadedState;

        try {
            loadedState = registeredHandler.ExpectedState switch {
                ExpectedState.Any      => await resolvedReader.Load<TState>(target, false, cancellationToken).NoContext(),
                ExpectedState.Existing => await resolvedReader.Load<TState>(target, true, cancellationToken).NoContext(),
                ExpectedState.New      => new(target.Stream, ExpectedStreamVersion.NoStream, []),
                _                      => throw new ArgumentOutOfRangeException(null, "Unknown expected state")
            };
        } catch (Exception e) when (e.IsExpectedStoreOutcome()) {
            return Error(e);
        }

        var state = source.SetId(loadedState.State);

        object[] result;
        TState   newState;

        try {
            // The handler can return a lazy collection, so its code might only run when the events are enumerated.
            // Applying new events to the state is a part of handling too, as it is for aggregates.
            result   = (await registeredHandler.Handler(state, loadedState.Events, command, cancellationToken).NoContext()).ToArray();
            newState = result.Aggregate(state, (current, evt) => current.When(evt));
        } catch (Exception e) when (e is not OperationCanceledException) {
            return Error(e);
        }

        // Zero in the global position would mean nothing, so the receiver needs to check the Changes.Length
        if (result.Length == 0) return Result<TState>.FromSuccess(newState, [], 0);

        var proposed = new ProposedAppend(target.Stream, loadedState.StreamVersion, [.. result.Select(x => new ProposedEvent(x, new()))]);
        var final    = registeredHandler.AmendAppend?.Invoke(proposed, command) ?? proposed;
        var events   = final.Events.Select(ToStreamEvent).ToArray();
        var changes  = result.Select(x => Change.FromEvent(x, _typeMap)).ToArray();

        AppendEventsResult storeResult;

        try {
            storeResult = await TypedPersistence.Commit(
                    resolvedWriter,
                    target,
                    final.StreamName,
                    final.ExpectedVersion,
                    result,
                    events,
                    new(loadedState.Origin ?? LoadOrigin.New(target), newState),
                    cancellationToken
                )
                .NoContext();
        } catch (Exception e) when (e.IsExpectedStoreOutcome()) {
            return Error(e);
        }

        Log.CommandHandled<TCommand>();

        return Result<TState>.FromSuccess(newState, changes, storeResult.GlobalPosition);

        static Result<TState> Error(Exception e) {
            Log.ErrorHandlingCommand<TCommand>(e);

            return Result<TState>.FromError(e, $"Error handling command {typeof(TCommand).Name}");
        }

        NewStreamEvent ToStreamEvent(ProposedEvent proposedEvent) {
            var streamEvent = new NewStreamEvent(Guid.NewGuid(), proposedEvent.Data, proposedEvent.Metadata);
            var evt         = registeredHandler.AmendEvent?.Invoke(streamEvent, command) ?? streamEvent;

            return amendEvent?.Invoke(evt) ?? evt;
        }
    }

    protected static StreamName GetStream(string id) => StreamName.ForState<TState>(id);

    /// <summary>
    /// Supplies the persistence catalog. Call it from the constructor when only handlers resolve bound stores, so there is no bound default store.
    /// Supplying the same catalog again has no effect.
    /// </summary>
    /// <param name="catalog">Persistence catalog</param>
    /// <exception cref="PersistenceConfigurationException">Thrown if the service already uses another catalog</exception>
    protected void UsePersistence(PersistenceCatalog catalog) {
        ArgumentNullException.ThrowIfNull(catalog);
        catalog.RejectOtherCatalog(_catalog, GetType());
        _catalog = catalog;
    }

    void IPersistenceAware.Bind(PersistenceCatalog catalog) => UsePersistence(catalog);

    internal void AddHandler<TCommand>(RegisteredHandler<TState> handler) where TCommand : class => _handlers.AddHandler<TCommand>(handler);
}
