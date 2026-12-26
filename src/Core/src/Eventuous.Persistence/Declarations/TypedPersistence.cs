// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Events to fold, with the version of the stream they were read from.
/// Without a state profile, the payload of an event that could not be deserialized is null.
/// </summary>
readonly record struct LoadedEvents(ExpectedStreamVersion Version, object[] Events);

/// <summary>
/// Loads and appends events of a resolved target. With a state profile, events are converted using its event map.
/// </summary>
static class TypedPersistence {
    /// <summary>
    /// Reads the whole stream. The result has no events and the <see cref="ExpectedStreamVersion.NoStream"/> version
    /// if there's no stream and <paramref name="failIfNotFound"/> is false.
    /// </summary>
    /// <exception cref="StreamNotFound">Thrown if there's no stream and <paramref name="failIfNotFound"/> is true</exception>
    /// <exception cref="EventMappingException">Thrown if a stored event cannot be converted</exception>
    /// <exception cref="InvalidOperationException">Thrown if the target has a profile and an event has no payload</exception>
    public static async Task<LoadedEvents> Load(IEventReader reader, PersistenceTarget target, bool failIfNotFound, CancellationToken cancellationToken) {
        var streamEvents = await reader.ReadStream(target.Stream, StreamReadPosition.Start, failIfNotFound, cancellationToken).NoContext();

        if (streamEvents.Length == 0) return new(ExpectedStreamVersion.NoStream, []);

        var events = new object[streamEvents.Length];

        for (var i = 0; i < events.Length; i++) {
            events[i] = GetPayload(streamEvents[i], target)!;
        }

        return new(new(streamEvents[^1].Revision), events);
    }

    /// <summary>
    /// Appends events to the stream. With a profile, the events must still be the given facts in the target stream,
    /// so amendments can only change event IDs and metadata.
    /// </summary>
    /// <param name="writer">Event writer</param>
    /// <param name="target">Resolved target</param>
    /// <param name="stream">Stream name after amendment</param>
    /// <param name="expectedVersion">Expected version of the stream</param>
    /// <param name="facts">Domain events behind the final state</param>
    /// <param name="events">Events after amendment, in the same order</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="OptimisticConcurrencyException">Thrown if the stream has another version</exception>
    /// <exception cref="EventMappingException">Thrown if an event cannot be converted, nothing is written</exception>
    /// <exception cref="InvalidOperationException">Thrown if the target has a profile and an amendment changed the stream or the facts,
    /// nothing is written</exception>
    public static async Task<AppendEventsResult> Commit(
            IEventWriter                writer,
            PersistenceTarget           target,
            StreamName                  stream,
            ExpectedStreamVersion       expectedVersion,
            IReadOnlyCollection<object> facts,
            NewStreamEvent[]            events,
            CancellationToken           cancellationToken
        ) {
        // Goes before the check for zero events, otherwise dropping all of them would look like success
        if (target.Profile != null) EnsureNotChanged(target.Stream, target.Profile, stream, facts, events);

        if (events.Length == 0) return AppendEventsResult.NoOp;

        var stored = target.Profile == null ? events : [.. events.Zip(facts, (evt, fact) => evt with { Payload = target.Profile.Events.ToStored(fact) })];

        try {
            return await writer.AppendEvents(stream, expectedVersion, stored, cancellationToken).NoContext();
        } catch (Exception e) when (e.InnerException?.Message.Contains("WrongExpectedVersion") == true) {
            throw new OptimisticConcurrencyException(stream, e);
        }
    }

    /// <summary>
    /// Gets the event to fold. Without a state profile, it is null if the event could not be deserialized.
    /// </summary>
    /// <exception cref="EventMappingException">Thrown if the stored event cannot be converted</exception>
    /// <exception cref="InvalidOperationException">Thrown if the target has a profile and the event has no payload</exception>
    public static object? GetPayload(StreamEvent streamEvent, PersistenceTarget target)
        => target.Profile == null ? streamEvent.Payload : ToDomain(streamEvent, target.Stream, target.Profile);

    static object ToDomain(StreamEvent streamEvent, StreamName stream, StateProfile profile)
        => streamEvent.Payload != null
            ? profile.Events.ToDomain(streamEvent.Payload)
            : throw new InvalidOperationException(
                $"Cannot load {profile.StateType.FullName} from stream {stream}, the event at revision {streamEvent.Revision} could not be deserialized. "
              + "Check that its type is registered"
            );

    static void EnsureNotChanged(
            StreamName                  target,
            StateProfile                profile,
            StreamName                  stream,
            IReadOnlyCollection<object> facts,
            NewStreamEvent[]            events
        ) {
        if (stream != target) throw Rejected($"changed the stream to {stream}");

        if (events.Length != facts.Count) throw Rejected($"changed the number of events from {facts.Count} to {events.Length}");

        var index = 0;

        foreach (var fact in facts) {
            if (!fact.Equals(events[index].Payload)) throw Rejected($"changed {fact.GetType().FullName} at index {index}");

            index++;
        }

        return;

        InvalidOperationException Rejected(string reason)
            => new($"Cannot store events of {profile.StateType.FullName} to stream {target}, an amendment {reason}. Only event metadata can be amended");
    }
}
