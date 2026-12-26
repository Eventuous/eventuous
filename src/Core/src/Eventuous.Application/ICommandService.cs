// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

// ReSharper disable UnusedTypeParameter

namespace Eventuous;

public interface ICommandService<TState> where TState : State<TState>, new() {
    /// <summary>
    /// Handles the command and returns the new state and events, or an error
    /// </summary>
    /// <param name="command">Command to handle</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <typeparam name="TCommand">Command type</typeparam>
    /// <returns><see cref="Result{TState}"/> of the execution. It's an error result when the command handler throws, when the expected
    /// stream doesn't exist, or when the stream version doesn't match the expected version.</returns>
    /// <exception cref="Exceptions.CommandHandlerNotFound{TCommand}">Thrown when there's no handler registered for the command type</exception>
    /// <exception cref="OperationCanceledException">Thrown when the operation is cancelled, also when the command handler throws it</exception>
    /// <remarks>Any other failure to load or store events, like an unavailable event store or an unknown event type, is thrown as is.</remarks>
    Task<Result<TState>> Handle<TCommand>(TCommand command, CancellationToken cancellationToken) where TCommand : class;
}

public interface ICommandService<T, TState, TId> : ICommandService<TState>
    where T : Aggregate<TState>
    where TState : State<TState>, new()
    where TId : Id;