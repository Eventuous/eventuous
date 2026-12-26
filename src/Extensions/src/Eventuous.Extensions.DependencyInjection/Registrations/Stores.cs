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
        /// Registers a singleton event reader.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReader<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventReader
            => AddReader<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers a singleton event reader.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventReader"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventReader<T>(Func<IServiceProvider, T> getService) where T : class, IEventReader
            => AddReader<T>(services, null, Describe(null, getService), getService);

        /// <summary>
        /// Registers a singleton event reader under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key as scoped or transient</exception>
        public IServiceCollection AddEventReader<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventReader
            => AddReader<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers a singleton event reader under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of <see cref="IEventReader"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key in a way that conflicts with this call</exception>
        public IServiceCollection AddEventReader<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventReader
            => AddReader<T>(services, EnsureKey(key), Describe(key, getService), getService);

        /// <summary>
        /// Registers a singleton event writer.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter
            => AddWriter<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers a singleton event writer.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventWriter<T>(Func<IServiceProvider, T> getService) where T : class, IEventWriter
            => AddWriter<T>(services, null, Describe(null, getService), getService);

        /// <summary>
        /// Registers a singleton event writer under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key as scoped or transient</exception>
        public IServiceCollection AddEventWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventWriter
            => AddWriter<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers a singleton event writer under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key in a way that conflicts with this call</exception>
        public IServiceCollection AddEventWriter<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventWriter
            => AddWriter<T>(services, EnsureKey(key), Describe(key, getService), getService);

        /// <summary>
        /// Registers a shared singleton event reader and writer.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReaderWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers a shared singleton event reader and writer.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class,
        /// which implements both <see cref="IEventReader"/> and <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventReaderWriter<T>(Func<IServiceProvider, T> getService) where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, null, Describe(null, getService), getService);

        /// <summary>
        /// Registers a shared singleton event reader and writer under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key as scoped or transient</exception>
        public IServiceCollection AddEventReaderWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers a shared singleton event reader and writer under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of the class,
        /// which implements both <see cref="IEventReader"/> and <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key in a way that conflicts with this call</exception>
        public IServiceCollection AddEventReaderWriter<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventWriter, IEventReader
            => AddReaderWriter<T>(services, EnsureKey(key), Describe(key, getService), getService);

        /// <summary>
        /// Registers one singleton as reader, writer, and event store.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventStore
            => AddStore<T>(services, null, Describe<T>(null));

        /// <summary>
        /// Registers one singleton as reader, writer, and event store.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class, which implements <see cref="IEventStore"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventStore<T>(Func<IServiceProvider, T> getService) where T : class, IEventStore
            => AddStore<T>(services, null, Describe(null, getService), getService);

        /// <summary>
        /// Registers one singleton as reader, writer, and event store under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key as scoped or transient</exception>
        public IServiceCollection AddEventStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(string key) where T : class, IEventStore
            => AddStore<T>(services, EnsureKey(key), Describe<T>(key));

        /// <summary>
        /// Registers one singleton as reader, writer, and event store under a key.
        /// Registrations without a key or with another key are neither used nor affected.
        /// </summary>
        /// <param name="key">Store key, use the same key in <c>AddPersistence</c> to declare streams and states of the store</param>
        /// <param name="getService">Function to create an instance of the class, which implements <see cref="IEventStore"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="InvalidOperationException">A requested interface is already registered under the same key, or <typeparamref name="T"/> is already registered under the same key in a way that conflicts with this call</exception>
        public IServiceCollection AddEventStore<T>(string key, Func<IServiceProvider, T> getService) where T : class, IEventStore
            => AddStore<T>(services, EnsureKey(key), Describe(key, getService), getService);
    }

    // The key is null for the default store in all the methods below

    static IServiceCollection AddReader<T>(IServiceCollection services, string? key, ServiceDescriptor store, Func<IServiceProvider, T>? getService = null)
        where T : class, IEventReader {
        var getStore = RegisterStore(services, key, store, getService, out var held, typeof(IEventReader));
        MapReader(services, key, getStore);
        PersistenceRegistrations.For(services).AddEndpoint(services, key, held, typeof(IEventReader));

        return services;
    }

    static IServiceCollection AddWriter<T>(IServiceCollection services, string? key, ServiceDescriptor store, Func<IServiceProvider, T>? getService = null)
        where T : class, IEventWriter {
        var getStore = RegisterStore(services, key, store, getService, out var held, typeof(IEventWriter));
        MapWriter(services, key, getStore);
        PersistenceRegistrations.For(services).AddEndpoint(services, key, held, typeof(IEventWriter));

        return services;
    }

    static IServiceCollection AddReaderWriter<T>(IServiceCollection services, string? key, ServiceDescriptor store, Func<IServiceProvider, T>? getService = null)
        where T : class, IEventReader, IEventWriter {
        var getStore = RegisterStore(services, key, store, getService, out var held, typeof(IEventReader), typeof(IEventWriter));
        MapReader(services, key, getStore);
        MapWriter(services, key, getStore);
        PersistenceRegistrations.For(services).AddEndpoint(services, key, held, typeof(IEventReader), typeof(IEventWriter));

        return services;
    }

    static IServiceCollection AddStore<T>(IServiceCollection services, string? key, ServiceDescriptor store, Func<IServiceProvider, T>? getService = null)
        where T : class, IEventStore {
        var getStore = RegisterStore(services, key, store, getService, out var held, StoreInterfaces);
        MapStore(services, key, getStore);
        PersistenceRegistrations.For(services).AddEndpoint(services, key, held, StoreInterfaces);

        return services;
    }

    internal static readonly Type[] StoreInterfaces = [typeof(IEventReader), typeof(IEventWriter), typeof(IEventStore)];

    /// <summary>
    /// Registers the store unless its type is already registered, and returns the function that resolves it.
    /// </summary>
    static Func<IServiceProvider, T> RegisterStore<T>(
            IServiceCollection         services,
            string?                    key,
            ServiceDescriptor          store,
            Func<IServiceProvider, T>? getService,
            out HeldStore?             held,
            params Type[]              interfaces
        ) where T : class {
        // It can throw, and a rejected registration must not change the collection
        var existing    = EnsureCanRegister(services, key, getService, interfaces);
        var persistence = PersistenceRegistrations.For(services);
        var heldStore   = existing == null ? null : persistence.GetHeldStore(existing) as HeldStore<T>;
        held = null;

        // A function can return a store interface. Registering its result as that interface would expose the store without tracing and binding.
        if (StoreInterfaces.Contains(typeof(T)) && getService != null) {
            if (key != null) {
                var keyed = new HeldStore<T>(getService);
                keyed.AddTo(services);

                return keyed.Get;
            }

            // Without declarations, the default store is exposed as is
            if (existing == null) {
                heldStore = new(getService);
                persistence.AddReplaceableStore(services, store, DescribeHeld(persistence, heldStore), getService, heldStore);
            }
        }
        else if (existing == null) {
            persistence.AddStore(services, store, getService);
        }

        held = heldStore;

        // The caller didn't ask for the interface that the function returns, so the store can't depend on who registers that interface later
        if (heldStore != null && !interfaces.Contains(typeof(T))) return sp => heldStore.TryGet(sp) ?? GetStore<T>(sp, key);

        return sp => GetStore<T>(sp, key);
    }

    /// <summary>
    /// Checks that the registration takes full effect, so nothing the caller asks for is silently ignored or replaced.
    /// Returns the existing registration of the store type, if there is one.
    /// </summary>
    static ServiceDescriptor? EnsureCanRegister<T>(IServiceCollection services, string? key, Func<IServiceProvider, T>? getService, Type[] interfaces) where T : class {
        EnsureNotRegistered(services, key, typeof(T), interfaces);

        var existing = FindRegistration(services, key, typeof(T));

        if (existing == null) return null;

        // Each interface resolves the store on its own, so they only share it when it's a singleton
        if (existing.Lifetime != ServiceLifetime.Singleton) {
            throw new InvalidOperationException(
                $"{typeof(T)} is already registered as {existing.Lifetime.ToString().ToLowerInvariant()}{WithKey(key)}, but it must be a singleton to be used as an event store, reader, or writer. "
              + "Remove that registration or change its lifetime to singleton."
            );
        }

        // With a key, each function that returns a store interface has its own store, and the existing registration isn't used
        var usesExisting = key == null || !StoreInterfaces.Contains(typeof(T));

        // The same factory can be used to register the reader and writer separately
        if (getService != null && usesExisting && !getService.Equals(PersistenceRegistrations.GetFactory(services, existing))) {
            throw new InvalidOperationException(
                $"{typeof(T)} is already registered{WithKey(key)}, so the factory for it would be ignored. "
              + "Remove the factory to use the existing registration, or use a different type for each store."
            );
        }

        return existing;
    }

    internal static void EnsureNotRegistered(IServiceCollection services, string? key, Type storeType, params Type[] interfaces) {
        var registered = interfaces.Where(type => FindRegistration(services, key, type) != null).Select(type => type.Name).ToArray();

        if (registered.Length == 0) return;

        throw new InvalidOperationException(
            $"Can't register {storeType} because these services are already registered{WithKey(key)}: {string.Join(", ", registered)}. "
          + "To replace them, remove the existing registrations first. To override only some of them, register those after adding the store."
        );
    }

    static string WithKey(string? key) => key == null ? "" : $" with key '{key}'";

    // The container uses the last registration
    internal static ServiceDescriptor? FindRegistration(IServiceCollection services, string? key, Type serviceType)
        => services.LastOrDefault(x => x.ServiceType == serviceType && Equals(x.ServiceKey, key));

    static void MapReader<T>(IServiceCollection services, string? key, Func<IServiceProvider, T> getStore) where T : class, IEventReader {
        var persistence = PersistenceRegistrations.For(services);
        var wrap        = GetReaderWrapper();
        persistence.TryAddInterface(services, key, sp => WrapOnce(persistence, key, getStore(sp), wrap));
    }

    static void MapWriter<T>(IServiceCollection services, string? key, Func<IServiceProvider, T> getStore) where T : class, IEventWriter {
        var persistence = PersistenceRegistrations.For(services);
        var wrap        = GetWriterWrapper();
        persistence.TryAddInterface(services, key, sp => WrapOnce(persistence, key, getStore(sp), wrap));
    }

    static void MapStore<T>(IServiceCollection services, string? key, Func<IServiceProvider, T> getStore) where T : class, IEventStore {
        var persistence = PersistenceRegistrations.For(services);
        Func<IServiceProvider, IEventStore> getWrapped;

        // A store that is already traced must not be wrapped: the wrapper would replace its registration and resolve itself
        if (EventuousDiagnostics.Enabled && typeof(T) != typeof(TracedEventStore)) {
            services.Add(Describe(key, sp => new TracedEventStore(getStore(sp))));
            getWrapped = sp => WrapOnce<IEventStore>(persistence, key, getStore(sp), _ => GetStore<TracedEventStore>(sp, key));
        }
        else {
            getWrapped = sp => WrapOnce<IEventStore>(persistence, key, getStore(sp), ForwardingEventStore.Wrap);
        }

        persistence.TryAddInterface(services, key, getWrapped);
        persistence.TryAddInterface<IEventReader>(services, key, getWrapped);
        persistence.TryAddInterface<IEventWriter>(services, key, getWrapped);
    }

    /// <summary>
    /// Wraps the store unless it comes from the default registration of a store interface that is already wrapped and bound.
    /// </summary>
    static T WrapOnce<T>(PersistenceRegistrations persistence, string? key, T store, Func<T, T> wrap) where T : class
        => key == null && persistence.IsBound(store) ? store : wrap(store);

    static ServiceDescriptor DescribeHeld<T>(PersistenceRegistrations persistence, HeldStore<T> held) where T : class {
        if (typeof(T) == typeof(IEventReader)) return DescribeAs(GetReaderWrapper());
        if (typeof(T) == typeof(IEventWriter)) return DescribeAs(GetWriterWrapper());

        return DescribeAs<IEventStore>(EventuousDiagnostics.Enabled ? TracedEventStore.Trace : ForwardingEventStore.Wrap);

        ServiceDescriptor DescribeAs<TInterface>(Func<TInterface, TInterface> wrap) where TInterface : class
            => persistence.DescribeInterface(
                null,
                sp => {
                    var roles = persistence.GetRoles(sp, held);

                    // Using a replica as a store would append to it
                    if (typeof(TInterface) == typeof(IEventStore) && roles != (StoreRoles.Reader | StoreRoles.Writer)) {
                        throw new PersistenceConfigurationException(
                            $"{nameof(IEventStore)} can't be used for the default store, because its function is only registered as the event {(roles == StoreRoles.Writer ? "writer" : "reader")}. "
                          + $"Use {nameof(IEventReader)} and {nameof(IEventWriter)}, or register one store for both using {nameof(AddEventStore)}"
                        );
                    }

                    return wrap((TInterface)(object)held.Get(sp));
                }
            );
    }

    static Func<IEventReader, IEventReader> GetReaderWrapper() => EventuousDiagnostics.Enabled ? TracedEventReader.Trace : ForwardingEventReader.Wrap;

    static Func<IEventWriter, IEventWriter> GetWriterWrapper() => EventuousDiagnostics.Enabled ? TracedEventWriter.Trace : ForwardingEventWriter.Wrap;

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

    // The default store doesn't need a container with keyed service support, unless it has declarations and comes from a function
    // that returns an interface: such a store is held by HeldStore, which is keyed
    internal static T GetStore<T>(IServiceProvider provider, string? key) where T : class
        => key == null ? provider.GetRequiredService<T>() : provider.GetRequiredKeyedService<T>(key);
}

/// <summary>
/// Store that only its own registration can resolve. The container creates and disposes it, but no public service type exposes it.
/// </summary>
sealed class HeldStore<T>(Func<IServiceProvider, object> create) : HeldStore where T : class {
    public override Type StoreType => typeof(T);

    public override void AddTo(IServiceCollection services) {
        services.TryAddSingleton<StoreOwner>();
        // The instance is the key, and the service type is not a store, so looking for stores with any key doesn't find it
        services.AddKeyedSingleton<object>(this, (sp, _) => sp.GetRequiredService<StoreOwner>().Own(create(sp)));
    }

    public T Get(IServiceProvider provider) => Unwrap(provider.GetRequiredKeyedService<object>(this));

    /// <summary>
    /// Gets the store, or null if the container doesn't have it because it was built without declarations.
    /// </summary>
    public T? TryGet(IServiceProvider provider)
        => provider is IKeyedServiceProvider && provider.GetKeyedService<object>(this) is { } store ? Unwrap(store) : null;

    static T Unwrap(object store) => (T)(store is StoreOwner.SharedStore shared ? shared.Store : store);
}

abstract class HeldStore {
    /// <summary>
    /// Store interface that the function returns.
    /// </summary>
    public abstract Type StoreType { get; }

    public abstract void AddTo(IServiceCollection services);
}

/// <summary>
/// The container disposes what it gets from each factory, so a store returned by several of them would be disposed several times.
/// This class gives each held store to the container only once.
/// </summary>
sealed class StoreOwner {
    readonly HashSet<object> _owned = new(ReferenceEqualityComparer.Instance);

    public object Own(object store) {
        lock (_owned) return _owned.Add(store) ? store : new SharedStore(store);
    }

    /// <summary>
    /// Isn't disposable, so it hides the store from the container.
    /// </summary>
    public sealed record SharedStore(object Store);
}
