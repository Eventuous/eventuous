// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Persistence;
using Eventuous.Shared;
using static Eventuous.FuncServiceDelegates;

namespace Eventuous;

public interface IDefineExpectedState<out TCommand, out TState> where TState : State<TState> where TCommand : class {
    /// <summary>
    /// Defines the expected stream state for handling the command.
    /// </summary>
    /// <param name="expectedState">Expected stream state</param>
    /// <returns></returns>
    IDefineStreamName<TCommand, TState> InState(ExpectedState expectedState);
}

[PublicAPI]
public interface IDefineStreamName<out TCommand, out TState> where TState : State<TState> where TCommand : class {
    /// <summary>
    /// Defines how to get the stream name from the command.
    /// </summary>
    /// <param name="getStream">A function to get the stream name from the command</param>
    /// <returns></returns>
    ICommandHandlerBuilder<TCommand, TState> GetStream(Func<TCommand, StreamName> getStream);

    /// <summary>
    /// Defines how to get the stream name from the command, asynchronously.
    /// </summary>
    /// <param name="getStream">A function to get the stream name from the command</param>
    /// <returns></returns>
    ICommandHandlerBuilder<TCommand, TState> GetStreamAsync(Func<TCommand, CancellationToken, ValueTask<StreamName>> getStream);

    /// <summary>
    /// Defines how to get the state identity from the command. The stream name comes from the stream declaration of the identity type.
    /// Handling the command returns an error with <see cref="PersistenceConfigurationException"/>, without reading or writing events,
    /// if the state is not declared in a stream of the identity type in the store used by the handler.
    /// </summary>
    /// <param name="getId">A function to get the state identity from the command</param>
    /// <typeparam name="TId">State identity type</typeparam>
    /// <returns></returns>
    ICommandHandlerBuilder<TCommand, TState> GetId<TId>(Func<TCommand, TId> getId) where TId : Id;

    /// <summary>
    /// Defines how to get the state identity from the command, asynchronously. The stream name comes from the stream declaration of the identity type.
    /// Handling the command returns an error with <see cref="PersistenceConfigurationException"/>, without reading or writing events,
    /// if the state is not declared in a stream of the identity type in the store used by the handler.
    /// </summary>
    /// <param name="getId">A function to get the state identity from the command</param>
    /// <typeparam name="TId">State identity type</typeparam>
    /// <returns></returns>
    ICommandHandlerBuilder<TCommand, TState> GetIdAsync<TId>(Func<TCommand, CancellationToken, ValueTask<TId>> getId) where TId : Id;
}

[PublicAPI]
public interface IDefineStore<out TCommand, out TState> where TState : State<TState> where TCommand : class {
    /// <summary>
    /// Defines how to resolve the event store from the command. It assigns both reader and writer.
    /// If not defined, the reader and writer provided by the functional service will be used.
    /// </summary>
    /// <param name="resolveStore">Function to resolve the event writer</param>
    /// <returns></returns>
    IDefineExecution<TCommand, TState> ResolveStore(Func<TCommand, IEventStore> resolveStore);
}

[PublicAPI]
public interface IDefineReader<out TCommand, out TState> where TState : State<TState> where TCommand : class {
    /// <summary>
    /// Defines how to resolve the event reader from the command.
    /// If not defined, the reader provided by the functional service will be used.
    /// </summary>
    /// <param name="resolveReader">Function to resolve the event reader</param>
    /// <returns></returns>
    IDefineWriter<TCommand, TState> ResolveReader(Func<TCommand, IEventReader> resolveReader);
}

[PublicAPI]
public interface IDefineWriter<out TCommand, out TState> where TState : State<TState> where TCommand : class {
    /// <summary>
    /// Defines how to resolve the event writer from the command.
    /// If not defined, the writer provided by the functional service will be used.
    /// </summary>
    /// <param name="resolveWriter">Function to resolve the event writer</param>
    /// <returns></returns>
    IDefineExecution<TCommand, TState> ResolveWriter(Func<TCommand, IEventWriter> resolveWriter);
}

public interface IDefineEventAmendment<out TCommand, out TState>
    where TState : State<TState>
    where TCommand : class {
    /// <summary>
    /// Amends the event before it gets stored.
    /// </summary>
    /// <param name="amendEvent">A function to amend the event</param>
    /// <returns></returns>
    IDefineStoreOrExecution<TCommand, TState> AmendEvent(AmendEvent<TCommand> amendEvent);
}

[PublicAPI]
public interface IDefineExecution<out TCommand, out TState> where TState : State<TState> where TCommand : class {
    /// <summary>
    /// Defines the action to take on the stream for the command. The expected state should be New for this to work.
    /// </summary>
    /// <param name="executeCommand">Function to be executed on the stream for the command</param>
    /// <returns></returns>
    IDefineAppendAmendment<TCommand> Act(Func<TCommand, NewEvents> executeCommand);

    /// <summary>
    /// Defines the action to take on the stream for the command. The expected state should be New for this to work.
    /// </summary>
    /// <param name="executeCommand">Function to be executed on a new stream for the command</param>
    /// <returns></returns>
    IDefineAppendAmendment<TCommand> ActAsync(Func<TCommand, CancellationToken, Task<NewEvents>> executeCommand);

    /// <summary>
    /// Defines the action to take on the stream for the command, asynchronously.
    /// </summary>
    /// <param name="executeCommand">Function to be executed on a stream for the command</param>
    /// <returns></returns>
    IDefineAppendAmendment<TCommand> Act(Func<TState, object[], TCommand, NewEvents> executeCommand);

    /// <summary>
    /// Defines the action to take on the new stream for the command, asynchronously.
    /// </summary>
    /// <param name="executeCommand">Function to be executed on a stream for the command</param>
    /// <returns></returns>
    IDefineAppendAmendment<TCommand> ActAsync(Func<TState, object[], TCommand, CancellationToken, Task<NewEvents>> executeCommand);
}

public interface IDefineStoreOrExecution<out TCommand, out TState>
    : IDefineStore<TCommand, TState>,
        IDefineReader<TCommand, TState>,
        IDefineWriter<TCommand, TState>,
        IDefineExecution<TCommand, TState>
    where TState : State<TState> where TCommand : class;

public interface ICommandHandlerBuilder<out TCommand, out TState>
    : IDefineStore<TCommand, TState>,
        IDefineReader<TCommand, TState>,
        IDefineWriter<TCommand, TState>,
        IDefineExecution<TCommand, TState>,
        IDefineEventAmendment<TCommand, TState>
    where TState : State<TState> where TCommand : class;

public class CommandHandlerBuilder<TCommand, TState>(CommandService<TState> service, IEventReader? reader, IEventWriter? writer)
    : IDefineExpectedState<TCommand, TState>,
        IDefineStreamName<TCommand, TState>,
        IDefineStoreOrExecution<TCommand, TState>,
        IDefineAppendAmendment<TCommand>,
        ICommandHandlerBuilder<TCommand, TState>
    where TState : State<TState>, new() where TCommand : class {
    ExpectedState                        _expectedState = ExpectedState.Any;
    GetStreamFromUntypedCommand<TState>? _getStream;
    ExecuteUntypedCommand<TState>?       _execute;
    Func<TCommand, IEventStore>?         _store;
    Func<TCommand, IEventReader>?        _reader;
    Func<TCommand, IEventWriter>?        _writer;
    AmendEvent<TCommand>?                _amendEvent;
    RegisteredHandler<TState>?           _handler;

    IDefineStreamName<TCommand, TState> IDefineExpectedState<TCommand, TState>.InState(ExpectedState expectedState) {
        _expectedState = expectedState;

        return this;
    }

    ICommandHandlerBuilder<TCommand, TState> IDefineStreamName<TCommand, TState>.GetStream(Func<TCommand, StreamName> getStream) {
        _getStream = (cmd, _) => ValueTask.FromResult<StreamSource<TState>>(new StreamByName<TState>(getStream((TCommand)cmd)));

        return this;
    }

    ICommandHandlerBuilder<TCommand, TState> IDefineStreamName<TCommand, TState>.GetStreamAsync(Func<TCommand, CancellationToken, ValueTask<StreamName>> getStream) {
        _getStream = async (cmd, token) => new StreamByName<TState>(await getStream((TCommand)cmd, token).NoContext());

        return this;
    }

    ICommandHandlerBuilder<TCommand, TState> IDefineStreamName<TCommand, TState>.GetId<TId>(Func<TCommand, TId> getId) {
        Ensure.NotNull(getId);
        _getStream = (cmd, _) => ValueTask.FromResult<StreamSource<TState>>(new StreamById<TState, TId>(getId((TCommand)cmd)));

        return this;
    }

    ICommandHandlerBuilder<TCommand, TState> IDefineStreamName<TCommand, TState>.GetIdAsync<TId>(Func<TCommand, CancellationToken, ValueTask<TId>> getId) {
        Ensure.NotNull(getId);
        _getStream = async (cmd, token) => new StreamById<TState, TId>(await getId((TCommand)cmd, token).NoContext());

        return this;
    }

    IDefineAppendAmendment<TCommand> IDefineExecution<TCommand, TState>.Act(Func<TState, object[], TCommand, NewEvents> executeCommand) {
        _execute = (state, events, command, _) => ValueTask.FromResult(executeCommand(state, events, (TCommand)command));
        _handler = Build();
        service.AddHandler<TCommand>(_handler);

        return this;
    }

    IDefineAppendAmendment<TCommand> IDefineExecution<TCommand, TState>.ActAsync(Func<TState, object[], TCommand, CancellationToken, Task<NewEvents>> executeCommand) {
        _execute = async (state, events, cmd, token) => await executeCommand(state, events, (TCommand)cmd, token).NoContext();
        _handler = Build();
        service.AddHandler<TCommand>(_handler);

        return this;
    }

    IDefineAppendAmendment<TCommand> IDefineExecution<TCommand, TState>.Act(Func<TCommand, NewEvents> executeCommand) {
        if (_expectedState != ExpectedState.New) {
            throw new InvalidOperationException("Action without state is only allowed for new streams");
        }

        _execute = (_, _, command, _) => ValueTask.FromResult(executeCommand((TCommand)command));
        _handler = Build();
        service.AddHandler<TCommand>(_handler);

        return this;
    }

    IDefineAppendAmendment<TCommand> IDefineExecution<TCommand, TState>.ActAsync(Func<TCommand, CancellationToken, Task<NewEvents>> executeCommand) {
        if (_expectedState != ExpectedState.New) {
            throw new InvalidOperationException("Action without state is only allowed for new streams");
        }

        _execute = executeCommand.AsExecute<TCommand, TState>();
        _handler = Build();
        service.AddHandler<TCommand>(_handler);

        return this;
    }

    IDefineWriter<TCommand, TState> IDefineReader<TCommand, TState>.ResolveReader(Func<TCommand, IEventReader> resolveReader) {
        _reader = Ensure.NotNull(resolveReader);

        return this;
    }

    IDefineExecution<TCommand, TState> IDefineWriter<TCommand, TState>.ResolveWriter(Func<TCommand, IEventWriter> resolveWriter) {
        _writer = Ensure.NotNull(resolveWriter);

        return this;
    }

    IDefineExecution<TCommand, TState> IDefineStore<TCommand, TState>.ResolveStore(Func<TCommand, IEventStore> resolveStore) {
        _store ??= Ensure.NotNull(resolveStore);

        return this;
    }

    IDefineStoreOrExecution<TCommand, TState> IDefineEventAmendment<TCommand, TState>.AmendEvent(AmendEvent<TCommand> amendEvent) {
        _amendEvent = amendEvent;

        return this;
    }

    void IDefineAppendAmendment<TCommand>.AmendAppend(AmendAppend<TCommand> amendAppend) {
        Ensure.NotNull(_handler, "Handler hasn't been built yet").AmendAppend = (append, cmd) => amendAppend(append, (TCommand)cmd);
    }

    RegisteredHandler<TState> Build() {
        return new(
            _expectedState,
            Ensure.NotNull(_getStream, $"Function to get the stream id from {typeof(TCommand).Name} is not defined"),
            Ensure.NotNull(_execute, $"Function to act on the stream for command {typeof(TCommand).Name} is not defined"),
            _store != null && _reader == null && _writer == null
                ? _store.AsResolveEndpoints()
                : (_reader ?? _store ?? DefaultResolveReader()).AsResolveEndpoints(_writer ?? _store ?? DefaultResolveWriter()),
            _amendEvent == null ? null : (evt, cmd) => _amendEvent(evt, (TCommand)cmd)
        );

        Func<TCommand, IEventWriter> DefaultResolveWriter() {
            ArgumentNullException.ThrowIfNull(writer);

            return _ => writer;
        }

        Func<TCommand, IEventReader> DefaultResolveReader() {
            ArgumentNullException.ThrowIfNull(reader);

            return _ => reader;
        }
    }
}
