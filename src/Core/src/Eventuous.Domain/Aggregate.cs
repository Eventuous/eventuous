// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

[PublicAPI]
public abstract class Aggregate<T> where T : State<T>, new() {
    /// <summary>
    /// The collection of previously persisted events. If the state is declared with replay points,
    /// these can be only the events from the newest one on, so business rules should use the state instead.
    /// </summary>
    public object[] Original { get; protected set; } = [];

    /// <summary>
    /// Get the list of pending changes (new events) within the scope of the current operation.
    /// </summary>
    public IReadOnlyCollection<object> Changes => _changesView ??= _changes.AsReadOnly();

    /// <summary>
    /// A collection with all the loaded and new events of the aggregate, see <see cref="Original"/>
    /// </summary>
    public IEnumerable<object> Current => Original.Concat(_changes);

    /// <summary>
    /// Clears all the pending changes. Normally not used. It Can be used for testing purposes.
    /// </summary>
    public void ClearChanges() {
        _changes.Clear();
        StateMatchesChanges = false;
    }

    /// <summary>
    /// The original version is the aggregate version we got from the store.
    /// It is used for optimistic concurrency to check if there were no changes made to the
    /// aggregate state between load and save for the current operation.
    /// </summary>
    public long OriginalVersion { get; private set; } = -1;

    /// <summary>
    /// The current version is set to the original version when the aggregate is loaded from the store.
    /// It should increase for each state transition performed within the scope of the current operation.
    /// </summary>
    public long CurrentVersion => OriginalVersion + _changes.Count;

    readonly List<object> _changes = [];

    // The view wraps the live list, so it can be created once and reused
    IReadOnlyCollection<object>? _changesView;

    /// <summary>
    /// Adds an event to the list of pending changes.
    /// </summary>
    /// <param name="evt">New domain event</param>
    protected void AddChange(object evt) {
        _changes.Add(evt);
        StateMatchesChanges = false;
    }

    /// <summary>
    /// Use this method to ensure you are operating on a new aggregate.
    /// </summary>
    /// <exception cref="DomainException"></exception>
    protected void EnsureDoesntExist(Func<Exception>? getException = null) {
        if (CurrentVersion >= 0)
            throw getException?.Invoke() ?? new DomainException($"{GetType().Name} already exists");
    }

    /// <summary>
    /// Use this method to ensure you are operating on an existing aggregate.
    /// </summary>
    /// <exception cref="DomainException"></exception>
    protected void EnsureExists(Func<Exception>? getException = null) {
        if (CurrentVersion < 0)
            throw getException?.Invoke() ?? new DomainException($"{GetType().Name} doesn't exist");
    }

    /// <summary>
    /// Applies a new event to the state, adds the event to the list of pending changes,
    /// and increases the current version.
    /// </summary>
    /// <param name="evt">New domain event to be applied</param>
    /// <returns>Previous and the new aggregate states</returns>
    protected (T PreviousState, T CurrentState) Apply<TEvent>(TEvent evt) where TEvent : class {
        var previous = State;
        var matches  = StateMatchesChanges;

        // Stays false if the state fails to apply the event, as the event is already added
        AddChange(evt);
        State               = State.When(evt);
        StateMatchesChanges = matches;

        return (previous, State);
    }

    public void Load(long version, IEnumerable<object?> events) {
        Origin              = null;
        StateMatchesChanges = false;

        Original        = [.. events.OfType<object>()];
        OriginalVersion = version;
        State           = Original.Aggregate(State, Fold);

        return;

        static T Fold(T state, object evt) => state.When(evt);
    }

    /// <summary>
    /// Loads the aggregate with events that were read by the library.
    /// </summary>
    /// <param name="version">Stream version</param>
    /// <param name="events">Events from the stream</param>
    /// <param name="origin">Describes where the events come from</param>
    internal void Restore(long version, IEnumerable<object?> events, object origin) {
        // A factory can give an instance that is already in use
        var isUnused = StateMatchesChanges && Origin == null && OriginalVersion == -1 && _changes.Count == 0;

        Load(version, events);
        Origin              = origin;
        StateMatchesChanges = isUnused;
    }

    /// <summary>
    /// Origin of the loaded events, or null if they were not loaded by the library.
    /// </summary>
    internal object? Origin { get; private set; }

    /// <summary>
    /// False if the state can be something else than the result of applying the original events and all the changes.
    /// </summary>
    internal bool StateMatchesChanges { get; private set; } = true;

    /// <summary>
    /// Returns the current aggregate state. Cannot be mutated from the outside.
    /// </summary>
    public T State { get; private set; } = new();
}
