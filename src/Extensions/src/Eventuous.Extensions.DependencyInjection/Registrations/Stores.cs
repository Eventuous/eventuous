// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

// ReSharper disable CheckNamespace

using Eventuous.Diagnostics;
using Eventuous.Diagnostics.Tracing;

namespace Microsoft.Extensions.DependencyInjection;

[PublicAPI]
public static partial class ServiceCollectionExtensions {
    /// <param name="services"></param>
    extension(IServiceCollection services) {
        /// <summary>
        /// Registers a singleton event reader, preserving existing registrations.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReader<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventReader
            => AddReader<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers a singleton event reader, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventReader"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReader<T>(Func<IServiceProvider, T> getService) where T : class, IEventReader
            => AddReader<T>(services, null, Describe(null, getService));

        /// <summary>
        /// Registers a singleton event reader under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventReader<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventReader
            => AddReader<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers a singleton event reader under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of <see cref="IEventReader"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventReader<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventReader
            => AddReader<T>(services, EnsureKey(key), Describe(key, getService));

        /// <summary>
        /// Registers a singleton event writer, preserving existing registrations.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter
            => AddWriter<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers a singleton event writer, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventWriter<T>(Func<IServiceProvider, T> getService) where T : class, IEventWriter
            => AddWriter<T>(services, null, Describe(null, getService));

        /// <summary>
        /// Registers a singleton event writer under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventWriter
            => AddWriter<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers a singleton event writer under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventWriter<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventWriter
            => AddWriter<T>(services, EnsureKey(key), Describe(key, getService));

        /// <summary>
        /// Registers a shared singleton event reader and writer, preserving existing registrations.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReaderWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers a shared singleton event reader and writer, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class,
        /// which implements both <see cref="IEventReader"/> and <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReaderWriter<T>(Func<IServiceProvider, T> getService) where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, null, Describe(null, getService));

        /// <summary>
        /// Registers a shared singleton event reader and writer under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventReaderWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers a shared singleton event reader and writer under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of the class,
        /// which implements both <see cref="IEventReader"/> and <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventReaderWriter<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, EnsureKey(key), Describe(key, getService));

        /// <summary>
        /// Registers one singleton as reader, writer, and event store, preserving existing registrations.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventStore
            => AddStore<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers one singleton as reader, writer, and event store, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class, which implements <see cref="IEventStore"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventStore<T>(Func<IServiceProvider, T> getService) where T : class, IEventStore
            => AddStore<T>(services, null, Describe(null, getService));

        /// <summary>
        /// Registers one singleton as reader, writer, and event store under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventStore
            => AddStore<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers one singleton as reader, writer, and event store under a key, preserving existing registrations of the same key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of the class, which implements <see cref="IEventStore"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient under the same key</exception>
        public IServiceCollection AddEventStore<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventStore
            => AddStore<T>(services, EnsureKey(key), Describe(key, getService));
    }

    // The key is null for the default store in all the methods below

    static IServiceCollection AddReader<T>(IServiceCollection services, string? key, ServiceDescriptor store) where T : class, IEventReader {
        if (TryAddStore<T>(services, key, store, StoreRoles.Reader, typeof(IEventReader))) MapReader<T>(services, key);

        return services;
    }

    static IServiceCollection AddWriter<T>(IServiceCollection services, string? key, ServiceDescriptor store) where T : class, IEventWriter {
        if (TryAddStore<T>(services, key, store, StoreRoles.Writer, typeof(IEventWriter))) MapWriter<T>(services, key);

        return services;
    }

    static IServiceCollection AddReaderWriter<T>(IServiceCollection services, string? key, ServiceDescriptor store) where T : class, IEventReader, IEventWriter {
        if (TryAddStore<T>(services, key, store, StoreRoles.Reader | StoreRoles.Writer, typeof(IEventReader), typeof(IEventWriter))) {
            MapReader<T>(services, key);
            MapWriter<T>(services, key);
        }

        return services;
    }

    static IServiceCollection AddStore<T>(IServiceCollection services, string? key, ServiceDescriptor store) where T : class, IEventStore {
        if (TryAddStore<T>(services, key, store, StoreRoles.Reader | StoreRoles.Writer, typeof(IEventReader), typeof(IEventWriter), typeof(IEventStore))) {
            MapStore<T>(services, key);
        }

        return services;
    }

    /// <summary>
    /// Records the roles of the store, and registers it if it's needed. Returns false if it isn't.
    /// The roles are recorded in both cases, otherwise existing registrations would hide a conflict.
    /// </summary>
    static bool TryAddStore<T>(IServiceCollection services, string? key, ServiceDescriptor store, StoreRoles roles, params Type[] interfaces) where T : class {
        // It can throw, and a rejected store must not be recorded
        var needed = NeedsStore<T>(services, key, interfaces);
        PersistenceRegistrations.For(services).AddEndpoint(key, roles);
        if (needed) services.TryAdd(store);

        return needed;
    }

    /// <summary>
    /// Checks if any of the requested interfaces isn't registered yet. When all of them are, the store must not be registered either:
    /// nothing would use it, but the container would validate it, and later registrations of the same type would pick it up.
    /// </summary>
    static bool NeedsStore<T>(IServiceCollection services, string? key, Type[] interfaces) where T : class {
        var needed = interfaces.Any(type => FindRegistration(services, key, type) == null);

        // Each interface resolves the store on its own, so they only share it when it's a singleton
        if (needed && FindRegistration(services, key, typeof(T)) is { Lifetime: not ServiceLifetime.Singleton } existing) {
            var withKey = key == null ? "" : $" with key '{key}'";

            throw new InvalidOperationException(
                $"{typeof(T)} is already registered as {existing.Lifetime.ToString().ToLowerInvariant()}{withKey}, but it must be a singleton to be used as an event store, reader, or writer. "
              + "Remove that registration or change its lifetime to singleton."
            );
        }

        return needed;
    }

    // The container uses the last registration
    static ServiceDescriptor? FindRegistration(IServiceCollection services, string? key, Type serviceType)
        => services.LastOrDefault(x => x.ServiceType == serviceType && Equals(x.ServiceKey, key));

    static void MapReader<T>(IServiceCollection services, string? key) where T : class, IEventReader {
        var persistence = PersistenceRegistrations.For(services);

        if (EventuousDiagnostics.Enabled) {
            services.TryAdd(Describe(key, sp => persistence.Bind(sp, key, TracedEventReader.Trace(GetStore<T>(sp, key)))));
        }
        else {
            services.TryAdd(Describe(key, sp => persistence.Bind(sp, key, ForwardingEventReader.Wrap(GetStore<T>(sp, key)))));
        }
    }

    static void MapWriter<T>(IServiceCollection services, string? key) where T : class, IEventWriter {
        var persistence = PersistenceRegistrations.For(services);

        if (EventuousDiagnostics.Enabled) {
            services.TryAdd(Describe(key, sp => persistence.Bind(sp, key, TracedEventWriter.Trace(GetStore<T>(sp, key)))));
        }
        else {
            services.TryAdd(Describe(key, sp => persistence.Bind(sp, key, ForwardingEventWriter.Wrap(GetStore<T>(sp, key)))));
        }
    }

    static void MapStore<T>(IServiceCollection services, string? key) where T : class, IEventStore {
        var persistence = PersistenceRegistrations.For(services);

        if (EventuousDiagnostics.Enabled) {
            services.TryAdd(Describe(key, sp => new TracedEventStore(GetStore<T>(sp, key))));
            services.TryAdd(Describe(key, sp => persistence.Bind<IEventStore>(sp, key, GetStore<TracedEventStore>(sp, key))));
            services.TryAdd(Describe(key, sp => persistence.Bind<IEventReader>(sp, key, GetStore<TracedEventStore>(sp, key))));
            services.TryAdd(Describe(key, sp => persistence.Bind<IEventWriter>(sp, key, GetStore<TracedEventStore>(sp, key))));
        }
        else {
            services.TryAdd(Describe(key, sp => persistence.Bind(sp, key, ForwardingEventStore.Wrap(GetStore<T>(sp, key)))));
            services.TryAdd(Describe(key, sp => persistence.Bind<IEventReader>(sp, key, ForwardingEventStore.Wrap(GetStore<T>(sp, key)))));
            services.TryAdd(Describe(key, sp => persistence.Bind<IEventWriter>(sp, key, ForwardingEventStore.Wrap(GetStore<T>(sp, key)))));
        }
    }

    internal static string EnsureKey(string? key) {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);

        return key;
    }

    internal static ServiceDescriptor Describe<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string? key) where T : class
        => key == null ? ServiceDescriptor.Singleton<T, T>() : ServiceDescriptor.KeyedSingleton<T, T>(key);

    internal static ServiceDescriptor Describe<T>(string? key, Func<IServiceProvider, T> getService) where T : class {
        ArgumentNullException.ThrowIfNull(getService);

        return key == null ? ServiceDescriptor.Singleton(getService) : ServiceDescriptor.KeyedSingleton(key, (sp, _) => getService(sp));
    }

    // Containers without support for keyed services still work with the default store
    internal static T GetStore<T>(IServiceProvider provider, string? key) where T : class
        => key == null ? provider.GetRequiredService<T>() : provider.GetRequiredKeyedService<T>(key);
}
