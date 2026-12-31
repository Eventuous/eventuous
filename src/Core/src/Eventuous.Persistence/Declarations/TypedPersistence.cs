// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

using static Diagnostics.PersistenceEventSource;

/// <summary>
/// Events to fold, with the version of the stream they were read from.
/// Without a state profile, the payload of an event that could not be deserialized is null.
/// There can be no events in an existing stream, if it only has generated snapshots that aren't used.
/// </summary>
/// <param name="Version">Version of the stream</param>
/// <param name="FromReplayPoint">True if the first event is a replay point of the state, so there can be older events in the stream</param>
/// <param name="SinceReplayPoint">Number of business events after the replay point, or in the whole stream if there's none</param>
/// <param name="Events">Events in the order of the stream</param>
readonly record struct LoadedEvents(ExpectedStreamVersion Version, bool FromReplayPoint, int SinceReplayPoint, object[] Events);

/// <summary>
/// Loads and appends events of a resolved target. With a state profile, events are converted using its event map.
/// </summary>
static class TypedPersistence {
    const int PageSize = 500;

    /// <summary>
    /// Reads the stream from the newest replay point of the state, which can be a generated snapshot, or the whole stream if there's none. The result has no events and the <see cref="ExpectedStreamVersion.NoStream"/> version
    /// if there's no stream and <paramref name="failIfNotFound"/> is false.
    /// </summary>
    /// <exception cref="StreamNotFound">Thrown if there's no stream and <paramref name="failIfNotFound"/> is true</exception>
    /// <exception cref="EventMappingException">Thrown if a stored event cannot be converted</exception>
    /// <exception cref="InvalidOperationException">Thrown if the target has a profile and an event has no payload,
    /// or if the stream cannot be read backwards consistently</exception>
    public static Task<LoadedEvents> Load(IEventReader reader, PersistenceTarget target, bool failIfNotFound, CancellationToken cancellationToken)
        => target.Profile is { HasReplayPoints: true } profile
            ? LoadFromReplayPoint(reader, target.Stream, profile, failIfNotFound, cancellationToken)
            : LoadAll(reader, target, failIfNotFound, cancellationToken);

    /// <summary>
    /// Reads the whole stream, even if the state has replay points
    /// </summary>
    /// <inheritdoc cref="Load"/>
    public static async Task<LoadedEvents> LoadAll(IEventReader reader, PersistenceTarget target, bool failIfNotFound, CancellationToken cancellationToken) {
        var streamEvents = await reader.ReadStream(target.Stream, StreamReadPosition.Start, failIfNotFound, cancellationToken).NoContext();

        if (streamEvents.Length == 0) return new(ExpectedStreamVersion.NoStream, false, 0, []);

        var events = new List<object>(streamEvents.Length);

        foreach (var streamEvent in streamEvents) {
            if (!SnapshotMark.IsSnapshot(streamEvent)) events.Add(GetPayload(streamEvent, target)!);
        }

        // Snapshots are left out, but they still count for the version
        return new(new(streamEvents[^1].Revision), false, events.Count, [.. events]);
    }

    static async Task<LoadedEvents> LoadFromReplayPoint(
            IEventReader      reader,
            StreamName        stream,
            StateProfile      profile,
            bool              failIfNotFound,
            CancellationToken cancellationToken
        ) {
        var   events   = new List<object>();
        var   position = StreamReadPosition.End;
        var   found    = false;
        var   since    = 0;
        long? version  = null;
        long? oldest   = null;

        while (true) {
            var received = 0;

            try {
                // Enumerated directly, as the reader doesn't need to get anything older than the replay point
                await foreach (var streamEvent in reader.ReadEventsBackwards(stream, position, PageSize, cancellationToken).NoContext(cancellationToken)) {
                    // Without this check, a reader that ignores the position would make the loop endless
                    if (streamEvent.Revision >= oldest) {
                        throw new InvalidOperationException(
                            $"Cannot load {profile.StateType.FullName} from stream {stream}, reading backwards returned revision {streamEvent.Revision} after {oldest}"
                        );
                    }

                    version ??= streamEvent.Revision;
                    oldest  =   streamEvent.Revision;
                    received++;

                    if (SnapshotMark.IsSnapshot(streamEvent)) {
                        if (RestoreSnapshot(streamEvent, stream, profile) is not { } snapshot) continue;

                        events.Add(snapshot);
                        found = true;

                        break;
                    }

                    var evt = ToDomain(streamEvent, stream, profile);
                    events.Add(evt);
                    found = profile.ReplayFrom.Contains(evt.GetType());

                    if (found) break;

                    since++;
                }
            } catch (StreamNotFound) when (version == null && !failIfNotFound) {
                break;
            } catch (StreamNotFound e) when (version != null) {
                // Callers can take a missing stream for a new one, but this one had events
                throw new InvalidOperationException($"Cannot load {profile.StateType.FullName}, stream {stream} disappeared while it was being read", e);
            }

            if (found || received == 0 || oldest == 0) break;

            position = new(oldest!.Value - 1);
        }

        if (version == null) return new(ExpectedStreamVersion.NoStream, false, 0, []);

        events.Reverse();

        return new(new(version.Value), found, since, [.. events]);
    }

    /// <summary>
    /// Appends events to the stream. With a profile, the events must still be the given facts in the target stream,
    /// so amendments can only change event IDs and metadata. If a snapshot of the state is due, it's the last event of the same append.
    /// </summary>
    /// <param name="writer">Event writer</param>
    /// <param name="target">Resolved target</param>
    /// <param name="stream">Stream name after amendment</param>
    /// <param name="expectedVersion">Expected version of the stream</param>
    /// <param name="facts">Domain events behind the final state</param>
    /// <param name="events">Events after amendment, in the same order</param>
    /// <param name="snapshotSource">State after the events, or null if it's not known to match them</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <exception cref="OptimisticConcurrencyException">Thrown if the stream has another version</exception>
    /// <exception cref="EventMappingException">Thrown if an event cannot be converted, nothing is written</exception>
    /// <exception cref="InvalidOperationException">Thrown if the target has a profile, and an amendment changed the stream or the facts
    /// or an event has a type used for snapshots in the same store, nothing is written</exception>
    public static async Task<AppendEventsResult> Commit(
            IEventWriter                writer,
            PersistenceTarget           target,
            StreamName                  stream,
            ExpectedStreamVersion       expectedVersion,
            IReadOnlyCollection<object> facts,
            NewStreamEvent[]            events,
            SnapshotSource?             snapshotSource,
            CancellationToken           cancellationToken
        ) {
        // Goes before the check for zero events, otherwise dropping all of them would look like success
        if (target.Profile != null) EnsureNotChanged(target.Stream, target.Profile, stream, facts, events);

        if (events.Length == 0) return AppendEventsResult.NoOp;

        // An amendment can copy both the ID and the metadata of a snapshot, and then the event would be skipped by the next load
        NewStreamEvent[] stored = [.. events.Select(SnapshotMark.Remove)];

        if (target.Profile != null) stored = [.. stored.Zip(facts, (evt, fact) => evt with { Payload = ToStored(fact, target.Stream, target.Profile) })];

        if (CreateSnapshot(target, expectedVersion, facts, snapshotSource) is { } snapshot) stored = [.. stored, snapshot];

        return await writer.AppendEvents(stream, expectedVersion, stored, cancellationToken).NoContext();
    }

    static object ToStored(object fact, StreamName stream, StateProfile profile) {
        EnsureNotReserved(fact);
        var stored = profile.Events.ToStored(fact);
        EnsureNotReserved(stored);

        return stored;

        void EnsureNotReserved(object evt) {
            if (!profile.ReservedTypes.Contains(evt.GetType())) return;

            throw new InvalidOperationException(
                $"Cannot store {evt.GetType().FullName} as an event of {profile.StateType.FullName} to stream {stream}, because it's used for generated snapshots"
            );
        }
    }

    static NewStreamEvent? CreateSnapshot(
            PersistenceTarget           target,
            ExpectedStreamVersion       expectedVersion,
            IReadOnlyCollection<object> facts,
            SnapshotSource?             source
        ) {
        if (target.Profile is not { Snapshot: { } rule } profile || source is not var (origin, state)) return null;

        // Two stores can have equal declarations, so the profiles are compared by reference
        var isSameTarget = ReferenceEquals(origin.Target.Profile, profile) && origin.Target.Stream == target.Stream;

        // With any other version, the stream can have events that the state doesn't know
        if (!isSameTarget || origin.Version != expectedVersion || !rule.IsDue(origin.SinceReplayPoint, facts, profile.ReplayFrom)) return null;

        try {
            var snapshot = rule.Create(state) ?? throw new InvalidOperationException("The snapshot function returned null");

            if (snapshot.GetType() != rule.EventType) {
                throw new InvalidOperationException($"The snapshot function returned {snapshot.GetType().FullName} instead of {rule.EventType.FullName}");
            }

            return SnapshotMark.CreateEvent(profile.Events.ToStored(snapshot));
        } catch (Exception e) {
            // The events are valid without a snapshot, so it must not fail the command
            Log.UnableToCreateSnapshot(profile.StateType, target.Stream, e);

            return null;
        }
    }

    /// <summary>
    /// Gets the event to fold. Without a state profile, it is null if the event could not be deserialized.
    /// </summary>
    /// <exception cref="EventMappingException">Thrown if the stored event cannot be converted</exception>
    /// <exception cref="InvalidOperationException">Thrown if the target has a profile and the event has no payload</exception>
    public static object? GetPayload(StreamEvent streamEvent, PersistenceTarget target)
        => target.Profile == null ? streamEvent.Payload : ToDomain(streamEvent, target.Stream, target.Profile);

    /// <summary>
    /// Gets the domain event of a generated snapshot, or null if the state cannot be restored from it: it's a snapshot of another state,
    /// it has an old contract that isn't converted, or the conversion fails. The load then goes on to older events.
    /// </summary>
    static object? RestoreSnapshot(StreamEvent streamEvent, StreamName stream, StateProfile profile) {
        if (profile.Snapshot is not { } rule) return null;

        if (streamEvent.Payload is not { } payload) {
            Log.SnapshotSkipped(profile.StateType, stream, streamEvent.Revision, "it could not be deserialized, check that its type is registered");

            return null;
        }

        var storedType = payload.GetType();
        // Without a rule to read it, the payload is the domain event, unless the map writes that one as another contract
        var domainType = profile.Events.GetDomainType(storedType) ?? (profile.Events.CanWrite(rule.EventType) ? null : storedType);

        if (domainType != rule.EventType) return null;

        try {
            return profile.Events.ToDomain(payload);
        } catch (EventMappingException e) {
            Log.SnapshotSkipped(profile.StateType, stream, streamEvent.Revision, $"it cannot be converted: {e}");

            return null;
        }
    }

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
