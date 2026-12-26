// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Extensions that bind event stores, readers and writers to a <see cref="PersistenceCatalog"/>.
/// The binding must be the outermost wrapper, so bind a store after adding tracing or an archive to it.
/// </summary>
[PublicAPI]
public static class PersistenceBindingExtensions {
    /// <summary>
    /// Binds an event store to the declarations of a logical store. A store that already has the same binding is returned as is.
    /// </summary>
    /// <param name="store">Event store</param>
    /// <param name="catalog">Persistence catalog</param>
    /// <param name="key">Store key, omit it for the default store</param>
    /// <returns>Event store that uses the declarations</returns>
    /// <exception cref="PersistenceConfigurationException">Thrown if the catalog has no store with the given key,
    /// or if the event store, or an endpoint it wraps, is already bound to another catalog or logical store</exception>
    public static IEventStore WithPersistence(this IEventStore store, PersistenceCatalog catalog, string? key = null)
        => Bind(store, catalog, key, static (inner, c, entry) => new BoundEventStore(inner, c, entry));

    /// <summary>
    /// Binds an event reader to the declarations of a logical store. A reader that already has the same binding is returned as is.
    /// </summary>
    /// <param name="reader">Event reader</param>
    /// <param name="catalog">Persistence catalog</param>
    /// <param name="key">Store key, omit it for the default store</param>
    /// <returns>Event reader that uses the declarations</returns>
    /// <exception cref="PersistenceConfigurationException">Thrown if the catalog has no store with the given key,
    /// or if the event reader, or an endpoint it wraps, is already bound to another catalog or logical store</exception>
    public static IEventReader WithPersistence(this IEventReader reader, PersistenceCatalog catalog, string? key = null)
        => Bind(reader, catalog, key, static (inner, c, entry) => new BoundEventReader(inner, c, entry));

    /// <summary>
    /// Binds an event writer to the declarations of a logical store. A writer that already has the same binding is returned as is.
    /// </summary>
    /// <param name="writer">Event writer</param>
    /// <param name="catalog">Persistence catalog</param>
    /// <param name="key">Store key, omit it for the default store</param>
    /// <returns>Event writer that uses the declarations</returns>
    /// <exception cref="PersistenceConfigurationException">Thrown if the catalog has no store with the given key,
    /// or if the event writer, or an endpoint it wraps, is already bound to another catalog or logical store</exception>
    public static IEventWriter WithPersistence(this IEventWriter writer, PersistenceCatalog catalog, string? key = null)
        => Bind(writer, catalog, key, static (inner, c, entry) => new BoundEventWriter(inner, c, entry));

    static T Bind<T>(T endpoint, PersistenceCatalog catalog, string? key, Func<T, PersistenceCatalog, StoreEntry, T> bind) where T : class {
        ArgumentNullException.ThrowIfNull(endpoint);
        ArgumentNullException.ThrowIfNull(catalog);

        var entry = catalog.GetEntry(key);

        if (entry == null) {
            if (key != null) {
                throw new PersistenceConfigurationException(
                    $"Cannot bind to {StoreEntry.GetDisplayName(key)}, it is not declared in the persistence catalog. Declare it or use the key of a declared store"
                );
            }

            entry = new(null, [], []);
        }

        foreach (var bound in FindBindings(endpoint)) {
            var (subject, advice) = ReferenceEquals(bound, endpoint) ? ("", "") : ("an endpoint it wraps is ", ". Bind only the outermost wrapper");

            if (!ReferenceEquals(bound.Catalog, catalog)) {
                throw new PersistenceConfigurationException(
                    $"Cannot bind to {entry.DisplayName}, {subject}already bound to {bound.Entry.DisplayName} of another persistence catalog{advice}"
                );
            }

            if (bound.Entry.Key != entry.Key) {
                throw new PersistenceConfigurationException(
                    $"Cannot bind to {entry.DisplayName}, {subject}already bound to {bound.Entry.DisplayName}{advice}"
                );
            }
        }

        return endpoint is IPersistenceBound ? endpoint : bind(endpoint, catalog, entry);
    }

    /// <summary>
    /// Gets the binding of the endpoint, or the bindings of the endpoints it wraps if it has none.
    /// </summary>
    internal static IEnumerable<IPersistenceBound> FindBindings(object? endpoint)
        => endpoint switch {
            IPersistenceBound bound => [bound],
            IWrapEndpoints wrapper  => wrapper.Inner.SelectMany(FindBindings),
            _                       => [],
        };
}

/// <summary>
/// Wrapper that isn't bound itself, but reports what it wraps, because the typed operations can't see a binding under it.
/// </summary>
interface IWrapEndpoints {
    IEnumerable<object> Inner { get; }
}

/// <summary>
/// Event store, reader or writer bound to one logical store of a persistence catalog.
/// </summary>
interface IPersistenceBound {
    PersistenceCatalog Catalog { get; }

    StoreEntry Entry { get; }
}

sealed class BoundEventStore(IEventStore inner, PersistenceCatalog catalog, StoreEntry entry) : IEventStore, IPersistenceBound {
    public PersistenceCatalog Catalog { get; } = catalog;

    public StoreEntry Entry { get; } = entry;

    public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => inner.ReadEvents(stream, start, count, cancellationToken);

    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => inner.ReadEventsBackwards(stream, start, count, cancellationToken);

    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        )
        => inner.AppendEvents(stream, expectedVersion, events, cancellationToken);

    // Without this, the default implementation would replace an atomic append of the inner store
    public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken)
        => inner.AppendEvents(appends, cancellationToken);

    public Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken = default) => inner.StreamExists(stream, cancellationToken);

    public Task TruncateStream(
            StreamName             stream,
            StreamTruncatePosition truncatePosition,
            ExpectedStreamVersion  expectedVersion,
            CancellationToken      cancellationToken = default
        )
        => inner.TruncateStream(stream, truncatePosition, expectedVersion, cancellationToken);

    public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken = default)
        => inner.DeleteStream(stream, expectedVersion, cancellationToken);
}

sealed class BoundEventReader(IEventReader inner, PersistenceCatalog catalog, StoreEntry entry) : IEventReader, IPersistenceBound {
    public PersistenceCatalog Catalog { get; } = catalog;

    public StoreEntry Entry { get; } = entry;

    public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => inner.ReadEvents(stream, start, count, cancellationToken);

    public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
        => inner.ReadEventsBackwards(stream, start, count, cancellationToken);
}

sealed class BoundEventWriter(IEventWriter inner, PersistenceCatalog catalog, StoreEntry entry) : IEventWriter, IPersistenceBound {
    public PersistenceCatalog Catalog { get; } = catalog;

    public StoreEntry Entry { get; } = entry;

    public Task<AppendEventsResult> AppendEvents(
            StreamName                          stream,
            ExpectedStreamVersion               expectedVersion,
            IReadOnlyCollection<NewStreamEvent> events,
            CancellationToken                   cancellationToken
        )
        => inner.AppendEvents(stream, expectedVersion, events, cancellationToken);

    // Without this, the default implementation would replace an atomic append of the inner writer
    public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken)
        => inner.AppendEvents(appends, cancellationToken);
}
