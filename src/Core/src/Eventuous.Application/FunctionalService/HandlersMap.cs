// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Diagnostics;
using Eventuous.Persistence;
using static Eventuous.FuncServiceDelegates;

namespace Eventuous;

record RegisteredHandler<TState>(
        ExpectedState                       ExpectedState,
        GetStreamFromUntypedCommand<TState> GetStream,
        ExecuteUntypedCommand<TState>       Handler,
        ResolveEndpointsFromCommand         ResolveEndpoints,
        AmendEventFromCommand?              AmendEvent
    ) where TState : State<TState>, new() {
    public AmendAppend? AmendAppend { get; set; }
}

/// <summary>
/// What a command says about the stream: its name or the ID of the state.
/// </summary>
abstract record StreamSource<TState> where TState : State<TState>, new() {
    public abstract PersistenceTarget Resolve(PersistenceCatalog? catalog, IEventReader reader, IEventWriter writer);

    public virtual TState SetId(TState state) => state;
}

sealed record StreamByName<TState>(StreamName Name) : StreamSource<TState> where TState : State<TState>, new() {
    public override PersistenceTarget Resolve(PersistenceCatalog? catalog, IEventReader reader, IEventWriter writer)
        => StreamResolver.ForStream<TState>(catalog, reader, writer, Name);
}

sealed record StreamById<TState, TId>(TId Id) : StreamSource<TState> where TState : State<TState>, new() where TId : Id {
    public override PersistenceTarget Resolve(PersistenceCatalog? catalog, IEventReader reader, IEventWriter writer)
        => StreamResolver.ForDeclaredId<TState, TId>(catalog, reader, writer, Id);

    public override TState SetId(TState state) => state.WithId(Id);
}

class HandlersMap<TState> where TState : State<TState>, new() {
    readonly TypeMap<RegisteredHandler<TState>> _typeMap = new();

    internal void AddHandler<TCommand>(RegisteredHandler<TState> handler) where TCommand : class {
        try {
            _typeMap.Add<TCommand>(handler);
            ApplicationEventSource.Log.CommandHandlerRegistered<TCommand>();
        } catch (Exceptions.DuplicateTypeException<TCommand>) {
            ApplicationEventSource.Log.CommandHandlerAlreadyRegistered<TCommand>();

            throw new Exceptions.CommandHandlerAlreadyRegistered<TCommand>();
        }
    }

    public bool TryGet<TCommand>([NotNullWhen(true)] out RegisteredHandler<TState>? handler) => _typeMap.TryGetValue<TCommand>(out handler);
}
