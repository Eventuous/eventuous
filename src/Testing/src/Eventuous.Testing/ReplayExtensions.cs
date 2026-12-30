// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Tools; using Shouldly;

namespace Eventuous.Testing;

/// <summary>
/// Checks for states declared with replay points
/// </summary>
[PublicAPI]
public static class ReplayExtensions {
    /// <param name="reader">Event reader or event store, bound to a <see cref="PersistenceCatalog"/></param>
    extension(IEventReader reader) {
        /// <summary>
        /// Checks that loading the state from its newest replay point gives the same state as folding the whole stream.
        /// The stream is read twice, so nothing should write to it at the same time.
        /// </summary>
        /// <param name="streamName">Name of the stream to read from</param>
        /// <param name="compare">Optional: function to compare the states, which should throw if they are different. It gets the state from the full history first.
        /// By default, only public members of the states are compared.</param>
        /// <param name="cancellationToken">Cancellation token</param>
        /// <typeparam name="TState">State type, declared with at least one replay point</typeparam>
        /// <exception cref="ShouldAssertException">Thrown if the states or stream versions are different, or if there's no replay point in the stream</exception>
        /// <exception cref="StreamNotFound">Thrown if there's no stream</exception>
        public async Task EnsureSameReplay<TState>(
                StreamName              streamName,
                Action<TState, TState>? compare           = null,
                CancellationToken       cancellationToken = default
            ) where TState : State<TState>, new() {
            var target = StreamResolver.ForStream<TState>(null, reader, null, streamName);
            var loaded = await TypedPersistence.Load(reader, target, true, cancellationToken).NoContext();

            loaded.FromReplayPoint.ShouldBeTrue($"{typeof(TState).FullName} was not loaded from a replay point, stream {streamName} has none or the state doesn't declare any");

            var replayed = new FoldedEventStream<TState>(streamName, loaded.Version, loaded.Events);
            var full     = await reader.LoadFullHistory<TState>(streamName, cancellationToken: cancellationToken).NoContext();

            replayed.StreamVersion.ShouldBe(full.StreamVersion, $"Stream {streamName} was changed during the check");

            if (compare != null) {
                compare(full.State, replayed.State);
            } else {
                replayed.State.ShouldBeEquivalentTo(full.State, $"{typeof(TState).FullName} loaded from the replay point is different from the one loaded from the full history");
            }
        }
    }
}
