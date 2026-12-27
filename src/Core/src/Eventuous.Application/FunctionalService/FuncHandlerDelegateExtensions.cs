// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

static partial class FuncServiceDelegates {
    internal static ExecuteUntypedCommand<TState> AsExecute<TCommand, TState>(this Func<TCommand, CancellationToken, Task<NewEvents>> execute)
        where TState : State<TState> where TCommand : class
        => async (_, _, command, token) => await execute((TCommand)command, token).NoContext();

    /// <summary>
    /// Each function runs once per command, so a store that serves as both endpoints is resolved only once.
    /// </summary>
    internal static ResolveEndpointsFromCommand AsResolveEndpoints<TCommand>(this Func<TCommand, IEventStore> resolveStore) where TCommand : class
        => cmd => {
            var store = resolveStore((TCommand)cmd);

            return (store, store);
        };

    internal static ResolveEndpointsFromCommand AsResolveEndpoints<TCommand>(
            this Func<TCommand, IEventReader> resolveReader,
            Func<TCommand, IEventWriter>      resolveWriter
        ) where TCommand : class
        => cmd => (resolveReader((TCommand)cmd), resolveWriter((TCommand)cmd));

    internal static AmendEventFromCommand AsAmendEvent<TCommand>(this AmendEvent<TCommand> amendEvent) where TCommand : class
        => (streamEvent, cmd) => amendEvent(streamEvent, (TCommand)cmd);
}
