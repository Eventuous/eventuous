// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Diagnostics.Tracing;
using Eventuous.Diagnostics;
using static Microsoft.Extensions.DependencyInjection.ServiceCollectionExtensions;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

[PublicAPI]
public static class StoreWithArchiveRegistrations {
    /// <param name="services"></param>
    extension(IServiceCollection services) {
        /// <summary>
        /// Registers an event store service as reader, writer, and event store
        /// </summary>
        /// <typeparam name="THotStore">Implementation of <see cref="IEventStore"/> that points to the hot store</typeparam>
        /// <typeparam name="TArchiveStore">Implementation of <see cref="IEventReader"/> that points to the archive</typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">An event store, reader, or writer is already registered</exception>
        public IServiceCollection AddEventStore
        <[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THotStore,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TArchiveStore>()
            where THotStore : class, IEventStore
            where TArchiveStore : class, IEventReader
            => AddStores<THotStore, TArchiveStore>(services, null);

        /// <summary>
        /// Registers an event store service as reader, writer, and event store under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="THotStore">Implementation of <see cref="IEventStore"/> that points to the hot store</typeparam>
        /// <typeparam name="TArchiveStore">Implementation of <see cref="IEventReader"/> that points to the archive</typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">An event store, reader, or writer is already registered under the same key</exception>
        public IServiceCollection AddEventStore
        <[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THotStore,
            [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TArchiveStore>(string key)
            where THotStore : class, IEventStore
            where TArchiveStore : class, IEventReader
            => AddStores<THotStore, TArchiveStore>(services, EnsureKey(key));

        /// <summary>
        /// Registers an event store service as reader, writer, and event store
        /// </summary>
        /// <param name="getHotStore">Function to create an instance of <see cref="IEventStore"/> that points to the hot store</param>
        /// <param name="getArchive">Function to create an instance of <see cref="IEventReader"/> that points to the archive store</param>
        /// <typeparam name="THotStore">Implementation of <see cref="IEventStore"/> that points to the hot store</typeparam>
        /// <typeparam name="TArchiveStore">Implementation of <see cref="IEventReader"/> that points to the archive</typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">An event store, reader, or writer is already registered</exception>
        public IServiceCollection AddEventStore<THotStore, TArchiveStore>(
                Func<IServiceProvider, THotStore>     getHotStore,
                Func<IServiceProvider, TArchiveStore> getArchive
            )
            where THotStore : class, IEventStore
            where TArchiveStore : class, IEventReader
            => AddTieredStore(services, null, sp => new(getHotStore(sp), getArchive(sp)));

        /// <summary>
        /// Registers an event store service as reader, writer, and event store under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <remarks>The container doesn't dispose the stores returned by the functions.</remarks>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getHotStore">Function to create an instance of <see cref="IEventStore"/> that points to the hot store</param>
        /// <param name="getArchive">Function to create an instance of <see cref="IEventReader"/> that points to the archive store</param>
        /// <typeparam name="THotStore">Implementation of <see cref="IEventStore"/> that points to the hot store</typeparam>
        /// <typeparam name="TArchiveStore">Implementation of <see cref="IEventReader"/> that points to the archive</typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">An event store, reader, or writer is already registered under the same key</exception>
        public IServiceCollection AddEventStore<THotStore, TArchiveStore>(
                string                                key,
                Func<IServiceProvider, THotStore>     getHotStore,
                Func<IServiceProvider, TArchiveStore> getArchive
            )
            where THotStore : class, IEventStore
            where TArchiveStore : class, IEventReader {
            EnsureKey(key);
            ArgumentNullException.ThrowIfNull(getHotStore);
            ArgumentNullException.ThrowIfNull(getArchive);

            return AddTieredStore(services, key, sp => new(getHotStore(sp), getArchive(sp)));
        }
    }

    // The key is null for the default store

    static IServiceCollection AddStores
    <[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] THotStore,
        [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] TArchiveStore>(IServiceCollection services, string? key)
        where THotStore : class, IEventStore
        where TArchiveStore : class, IEventReader {
        // The container can't create an interface, but the application can register its own one. Store interfaces would also conflict with the tiered store.
        foreach (var type in new[] { typeof(THotStore), typeof(TArchiveStore) }) {
            if (StoreInterfaces.Contains(type) || type.IsAbstract && FindRegistration(services, key, type) == null) throw new InvalidOperationException($"Can't create {type}. Use the type that implements it, or the overload with functions.");
        }

        EnsureNotRegistered(services, key, typeof(TieredEventStore), StoreInterfaces);
        services.TryAdd(Describe<THotStore>(key));
        services.TryAdd(Describe<TArchiveStore>(key));

        return AddTieredStore(services, key, sp => new(GetStore<THotStore>(sp, key), GetStore<TArchiveStore>(sp, key)));
    }

    static IServiceCollection AddTieredStore(IServiceCollection services, string? key, Func<IServiceProvider, TieredEventStore> getStore) {
        EnsureNotRegistered(services, key, typeof(TieredEventStore), StoreInterfaces);

        var persistence = PersistenceRegistrations.For(services);
        services.Add(Describe(key, getStore));

        if (EventuousDiagnostics.Enabled) {
            persistence.AddInterface(services, key, sp => TracedEventStore.Trace(GetStore<TieredEventStore>(sp, key)));
        }
        else {
            persistence.AddInterface<IEventStore>(services, key, sp => GetStore<TieredEventStore>(sp, key));
        }

        persistence.AddInterface<IEventReader>(services, key, sp => GetStore<IEventStore>(sp, key));
        persistence.AddInterface<IEventWriter>(services, key, sp => GetStore<IEventStore>(sp, key));
        persistence.AddEndpoint(services, key, null, StoreInterfaces);

        return services;
    }
}
