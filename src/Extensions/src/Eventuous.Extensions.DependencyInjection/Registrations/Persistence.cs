// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Microsoft.Extensions.Hosting;

// ReSharper disable once CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

[PublicAPI]
public static class PersistenceRegistrationExtensions {
    /// <param name="services"></param>
    extension(IServiceCollection services) {
        /// <summary>
        /// Declares the streams and states of the default store, which is the one registered without a key.
        /// Stores and command services use the declarations regardless of the registration order.
        /// Calling it again adds to the same declarations.
        /// </summary>
        /// <remarks>
        /// Only stores registered using <c>AddEventStore</c>, <c>AddEventReaderWriter</c>, <c>AddEventReader</c> and <c>AddEventWriter</c>
        /// are bound to the declarations. Stores registered in any other way, such as <c>AddSingleton&lt;IEventStore&gt;</c>
        /// or the obsolete <c>AddAggregateStore</c>, are not. The catalog isn't created if the container would use such a registration
        /// instead of an interface that these methods supply.
        /// <para>
        /// The declarations are available as a singleton <see cref="PersistenceCatalog"/>. It's created when the host starts,
        /// or when a store is resolved for the first time. Invalid declarations and conflicting store registrations
        /// cause <see cref="PersistenceConfigurationException"/> at that point.
        /// </para>
        /// </remarks>
        /// <returns>Builder for the declarations of the default store</returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the catalog is already created from these registrations,
        /// or if the service collection is a copy that shares declarations with another collection</exception>
        public LogicalStoreBuilder AddPersistence() => Declare(services, null);

        /// <summary>
        /// Declares the streams and states of the store registered with the given key.
        /// Stores and command services use the declarations regardless of the registration order.
        /// Calling it again with the same key adds to the same declarations.
        /// </summary>
        /// <remarks>
        /// Only stores registered with the same key using <c>AddEventStore</c>, <c>AddEventReaderWriter</c>, <c>AddEventReader</c>
        /// and <c>AddEventWriter</c> are bound to the declarations. The catalog isn't created if the container would use another registration
        /// instead of an interface that these methods supply. A store with several keys needs declarations for each of them.
        /// If the key has only a reader or only a writer, the missing one is never taken from another store.
        /// <para>
        /// The declarations are a part of the same <see cref="PersistenceCatalog"/> as the ones of the default store.
        /// Using a key with no store registered causes <see cref="PersistenceConfigurationException"/> when the catalog is created.
        /// </para>
        /// </remarks>
        /// <param name="key">Store key</param>
        /// <returns>Builder for the declarations of the store</returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="PersistenceConfigurationException">Thrown if the catalog is already created from these registrations,
        /// or if the service collection is a copy that shares declarations with another collection</exception>
        public LogicalStoreBuilder AddPersistence(string key) => Declare(services, ServiceCollectionExtensions.EnsureKey(key));

        /// <summary>
        /// Declares the event map of a state in the default store. The state keeps its existing stream names.
        /// </summary>
        /// <param name="events">Event map</param>
        /// <typeparam name="TState">State type</typeparam>
        /// <returns>The same service collection</returns>
        /// <exception cref="PersistenceConfigurationException">Thrown if the state is already declared in the default store,
        /// if the catalog is already created from these registrations, or if the service collection is a copy
        /// that shares declarations with another collection</exception>
        public IServiceCollection AddPersistence<TState>(EventMap events) where TState : State<TState>, new() {
            services.AddPersistence().State<TState>(events);

            return services;
        }

        /// <summary>
        /// Declares the event map of a state in the store registered with the given key. The state keeps its existing stream names.
        /// </summary>
        /// <param name="key">Store key</param>
        /// <param name="events">Event map</param>
        /// <typeparam name="TState">State type</typeparam>
        /// <returns>The same service collection</returns>
        /// <exception cref="ArgumentException">The key is null, empty or blank</exception>
        /// <exception cref="PersistenceConfigurationException">Thrown if the state is already declared in the same store,
        /// if the catalog is already created from these registrations, or if the service collection is a copy
        /// that shares declarations with another collection</exception>
        public IServiceCollection AddPersistence<TState>(string key, EventMap events) where TState : State<TState>, new() {
            services.AddPersistence(key).State<TState>(events);

            return services;
        }
    }

    static LogicalStoreBuilder Declare(IServiceCollection services, string? key) {
        var registrations = PersistenceRegistrations.For(services);

        if (!registrations.HasDeclarations) {
            registrations.AddCatalog(services);
            services.AddHostedService<PersistenceCatalogInitializer>();
            registrations.ReplaceRegistrations(services);
        }
        else if (!services.Any(x => x.ServiceType == typeof(DeclaredCatalog))) {
            // Without the catalog, stores in this collection would silently ignore the declarations
            throw new PersistenceConfigurationException(
                "The service collection has no persistence catalog, but its registrations already have declarations. "
              + "This happens to a copy of another service collection when AddPersistence was called for the other one. "
              + "Register the stores in a new service collection instead of copying them"
            );
        }

        return registrations.Declare(services, key);
    }
}

[Flags]
enum StoreRoles {
    Reader = 1,
    Writer = 2,
}

/// <summary>
/// Collects store endpoints and persistence declarations of one service collection.
/// </summary>
sealed class PersistenceRegistrations {
    readonly List<Endpoint>   _endpoints    = [];
    readonly HashSet<string?> _declaredKeys = [];
    readonly HashSet<string?> _catalogKeys  = [];
    readonly Lock             _lock         = new();

    // Stores created by functions that return a store interface, by the registration of that interface for the default store
    readonly Dictionary<ServiceDescriptor, HeldStore> _heldStores = [];

    // Store types registered by this package, with the function that creates the store if there is one
    readonly Dictionary<ServiceDescriptor, Delegate?> _stores = [];

    // Registrations of store interfaces that supply bound endpoints
    readonly HashSet<ServiceDescriptor> _interfaces = [];

    // Registrations made before the first declaration
    readonly List<ReplaceableRegistration> _replaceable = [];

    int                        _declarationCount;
    PersistenceCatalogBuilder? _builder;
    ServiceDescriptor?         _catalog;

    public bool HasDeclarations => _builder != null;

    /// <summary>
    /// Gets the instance that belongs to the service collection.
    /// </summary>
    public static PersistenceRegistrations For(IServiceCollection services) {
        if (Find(services) is { } existing) return existing;

        var registrations = new PersistenceRegistrations();
        services.AddSingleton(registrations);

        return registrations;
    }

    static PersistenceRegistrations? Find(IServiceCollection services)
        => services.FirstOrDefault(x => x.ServiceType == typeof(PersistenceRegistrations) && !x.IsKeyedService)?.ImplementationInstance as PersistenceRegistrations;

    /// <summary>
    /// Records the interfaces supplied by a store registration. Must be called after registering them.
    /// </summary>
    /// <param name="services">Service collection</param>
    /// <param name="key">Store key, null for the default store</param>
    /// <param name="held">Store created by a function that returns a store interface for the default store</param>
    /// <param name="interfaces">Interfaces that the caller asked for</param>
    public void AddEndpoint(IServiceCollection services, string? key, HeldStore? held, params Type[] interfaces) {
        var endpoint = new Endpoint(key, interfaces.ToDictionary(x => x, x => ServiceCollectionExtensions.FindRegistration(services, key, x)!), held);
        _endpoints.Add(endpoint);
        // Each provider gets the endpoints that existed when it was built
        services.AddSingleton(endpoint);
    }

    /// <summary>
    /// Adds the catalog under its public type, which the application can register too, and under a private type that the stores use.
    /// </summary>
    public void AddCatalog(IServiceCollection services) {
        _catalog = ServiceDescriptor.Singleton(sp => sp.GetRequiredService<DeclaredCatalog>().Catalog);
        services.AddSingleton(sp => Build(sp, services));
        services.Add(_catalog);
    }

    /// <summary>
    /// Adds the registration of a store interface that supplies a bound endpoint.
    /// </summary>
    public void AddInterface<T>(IServiceCollection services, string? key, Func<IServiceProvider, T> getEndpoint) where T : class
        => services.Add(DescribeInterface(key, getEndpoint));

    /// <summary>
    /// Adds the registration of a store interface that supplies a bound endpoint, unless the interface is already registered.
    /// </summary>
    public void TryAddInterface<T>(IServiceCollection services, string? key, Func<IServiceProvider, T> getEndpoint) where T : class
        => services.TryAdd(DescribeInterface(key, getEndpoint));

    /// <summary>
    /// Creates the registration of a store interface that supplies a bound endpoint.
    /// </summary>
    public ServiceDescriptor DescribeInterface<T>(string? key, Func<IServiceProvider, T> getEndpoint) where T : class {
        var descriptor = ServiceCollectionExtensions.Describe(key, sp => Bind(sp, key, getEndpoint(sp)));
        _interfaces.Add(descriptor);

        return descriptor;
    }

    /// <summary>
    /// Adds the registration of a store type, which has none yet.
    /// </summary>
    public void AddStore(IServiceCollection services, ServiceDescriptor store, Delegate? getService) {
        services.Add(store);
        _stores.Add(store, getService);
    }

    /// <summary>
    /// Adds the registration of a store interface, which has none yet. See <see cref="AddReplaceable"/>.
    /// </summary>
    public void AddReplaceableStore(
            IServiceCollection         services,
            ServiceDescriptor          plain,
            ServiceDescriptor          bound,
            Delegate                   getService,
            HeldStore                  held
        ) {
        AddReplaceable(services, plain, bound, held.AddTo);
        _heldStores.Add(plain, held);
        _heldStores.Add(bound, held);
        _stores.Add(plain, getService);
        _stores.Add(bound, getService);
    }

    /// <summary>
    /// Gets the store behind the registration of a store interface, or null if the application registered it.
    /// </summary>
    public HeldStore? GetHeldStore(ServiceDescriptor descriptor) => _heldStores.GetValueOrDefault(descriptor);

    /// <summary>
    /// Gets the function that creates the store, or null if there is none. For keyed stores, the registration only has a wrapper of it.
    /// </summary>
    public static Delegate? GetFactory(IServiceCollection services, ServiceDescriptor store) {
        // A rejected registration must not change the collection, so this can't add anything
        if (Find(services)?._stores.TryGetValue(store, out var factory) == true) return factory;

        return store.IsKeyedService ? store.KeyedImplementationFactory : store.ImplementationFactory;
    }

    /// <summary>
    /// Gets the roles that the store has in the given provider. The one registered as a store has both of them.
    /// </summary>
    public StoreRoles GetRoles(IServiceProvider provider, HeldStore store)
        => GetDeclaredCatalog(provider) is { } declared ? declared.Roles.GetValueOrDefault(store) : StoreRoles.Reader | StoreRoles.Writer;

    /// <summary>
    /// Registers a command service. The container creates it as usual unless there are declarations, because only then it needs the catalog.
    /// </summary>
    public void AddCommandService<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>(IServiceCollection services) where T : class {
        var bound = ServiceDescriptor.Singleton(sp => BindService(sp, ActivatorUtilities.CreateInstance<T>(sp)));
        AddReplaceable(services, ServiceDescriptor.Singleton<T, T>(), bound);
    }

    /// <summary>
    /// Adds the bound registration if there are declarations. Otherwise, adds the plain one, which the first declaration replaces with the bound one.
    /// </summary>
    /// <param name="services">Service collection</param>
    /// <param name="plain">Registration without declarations</param>
    /// <param name="bound">Registration with declarations</param>
    /// <param name="addDependencies">Function to add other registrations that the bound one needs</param>
    void AddReplaceable(IServiceCollection services, ServiceDescriptor plain, ServiceDescriptor bound, Action<IServiceCollection>? addDependencies = null) {
        if (HasDeclarations) {
            services.Add(bound);
            addDependencies?.Invoke(services);

            return;
        }

        services.Add(plain);
        _replaceable.Add(new(plain, bound, addDependencies));
    }

    /// <summary>
    /// Makes services registered before the first declaration use the catalog. Registrations that were removed since then stay removed.
    /// </summary>
    public void ReplaceRegistrations(IServiceCollection services) {
        foreach (var (plain, bound, addDependencies) in _replaceable) {
            // Descriptors are compared by reference, so it never finds other registrations of the same service
            var index = services.IndexOf(plain);

            if (index < 0) {
                // The interface can be removed, but the reader or writer that uses the same store needs its dependencies
                if (_heldStores.TryGetValue(plain, out var held) && _endpoints.Exists(x => x.Held == held && IsUsed(services, x))) addDependencies?.Invoke(services);

                continue;
            }

            services[index] = bound;

            foreach (var endpoint in _endpoints) {
                if (endpoint.Interfaces.TryGetValue(plain.ServiceType, out var used) && used == plain) endpoint.Interfaces[plain.ServiceType] = bound;
            }

            addDependencies?.Invoke(services);
        }

        _replaceable.Clear();
    }

    public LogicalStoreBuilder Declare(IServiceCollection services, string? key) {
        _builder ??= new();
        _builder.EnsureNotFrozen();
        // Each provider gets the declarations that existed when it was built. The collection can be read-only, so it goes first.
        services.AddSingleton(new Declaration());
        var store = _builder.Store(key);
        _declaredKeys.Add(key);
        _declarationCount++;

        return store;
    }

    /// <summary>
    /// Binds a store, reader or writer to the catalog. Without declarations, it only keeps the binding that the application made itself.
    /// It must get the outermost instance, and <typeparamref name="T"/> must be the interface it's registered as.
    /// </summary>
    T Bind<T>(IServiceProvider provider, string? key, T endpoint) where T : class {
        if (GetCatalog(provider) is not { } catalog) {
            // Tracing or the archive can hide the binding of a store that they wrap, and typed operations only accept the outermost one.
            // Different bindings are left as is, so the operations reject them.
            var bindings = PersistenceBindingExtensions.FindBindings(endpoint).Select(x => (x.Catalog, x.Entry.Key)).Distinct().ToArray();

            if (bindings.Length != 1) return endpoint;

            (catalog, key) = bindings[0];
        }

        if (typeof(T) == typeof(IEventStore)) return (T)((IEventStore)endpoint).WithPersistence(catalog, key);
        if (typeof(T) == typeof(IEventReader)) return (T)((IEventReader)endpoint).WithPersistence(catalog, key);
        if (typeof(T) == typeof(IEventWriter)) return (T)((IEventWriter)endpoint).WithPersistence(catalog, key);

        throw new ArgumentException($"{typeof(T)} is not an event store, reader or writer interface", nameof(endpoint));
    }

    /// <summary>
    /// Checks if the store is already bound because of the declarations.
    /// </summary>
    public bool IsBound(object store) => HasDeclarations && store is IPersistenceBound;

    /// <summary>
    /// Supplies the catalog to a command service if it can use one and there are declarations.
    /// </summary>
    public T BindService<T>(IServiceProvider provider, T service) where T : class {
        if (service is IPersistenceAware aware && GetCatalog(provider) is { } catalog) aware.Bind(catalog);

        return service;
    }

    /// <summary>
    /// Creates the catalog. It must not resolve stores because they need the catalog.
    /// </summary>
    DeclaredCatalog Build(IServiceProvider provider, IServiceCollection services) {
        // The collection can change after building the provider. Only what the provider has, and what is still in the collection, is trusted.
        var endpoints = provider.GetServices<Endpoint>().ToArray();
        RejectLaterDeclarations(provider);
        ValidateEndpoints(services, endpoints);
        RejectDirectRegistrations(services, endpoints);

        var typeMapper = provider.GetService<ITypeMapper>() ?? TypeMap.Instance;
        var catalog    = CreateCatalog();

        RejectSerializerWithOtherNames();

        if (provider.GetService<StreamNameMap>() is { } streamNameMap) catalog.RejectLegacyMap(streamNameMap);

        return new(catalog, GetHeldStoreRoles(services, endpoints));

        void RejectSerializerWithOtherNames() {
            IEventSerializer? serializer;

            try {
                // Stores are singletons, so they get the serializer from the root provider too
                serializer = provider.GetService<IEventSerializer>();
            } catch (InvalidOperationException) {
                // The serializer can need a scoped service. If it fails for another reason, it fails here again, or gets checked.
                RejectScopedSerializerWithOtherNames();
                serializer = null;
            }

            RejectOtherNames(serializer ?? EventSerializer.Current);
        }

        void RejectScopedSerializerWithOtherNames() {
            var scope = provider.CreateAsyncScope();

            try {
                RejectOtherNames(scope.ServiceProvider.GetService<IEventSerializer>());
            } finally {
                // Services with only asynchronous disposal can't be disposed synchronously.
                // Disposal can need the synchronization context of this thread, which is blocked, so it runs without one.
                Task.Run(() => scope.DisposeAsync().AsTask()).GetAwaiter().GetResult();
            }
        }

        void RejectOtherNames(IEventSerializer? serializer) {
            if (serializer is IUseTypeMapper x) _builder!.RejectOtherNames(typeMapper, x.TypeMapper);
        }

        PersistenceCatalog CreateCatalog() {
            // One collection can have several providers, and each of them creates its own catalog
            lock (_lock) {
                var builder = _builder ??= new();

                // An endpoint without declarations gets an empty entry, so using it for a declared state fails with a clear reason.
                // The builder doesn't accept new entries after the first catalog, so it only gets each of them once.
                foreach (var endpoint in _endpoints) {
                    if (_catalogKeys.Contains(endpoint.Key)) continue;

                    builder.Store(endpoint.Key);
                    _catalogKeys.Add(endpoint.Key);
                }

                return builder.Build(typeMapper);
            }
        }
    }

    // A provider built before the first declaration doesn't have the catalog
    DeclaredCatalog? GetDeclaredCatalog(IServiceProvider provider) => HasDeclarations ? provider.GetService<DeclaredCatalog>() : null;

    PersistenceCatalog? GetCatalog(IServiceProvider provider) => GetDeclaredCatalog(provider)?.Catalog;

    // The application can remove a store to register another one
    static bool IsUsed(IServiceCollection services, Endpoint endpoint) => endpoint.Interfaces.Values.Any(services.Contains);

    static Dictionary<HeldStore, StoreRoles> GetHeldStoreRoles(IServiceCollection services, Endpoint[] endpoints) {
        var roles = new Dictionary<HeldStore, StoreRoles>();

        foreach (var endpoint in endpoints) {
            if (endpoint.Held is not { } held) continue;

            var used = endpoint.Interfaces.Where(x => services.Contains(x.Value)).Aggregate(default(StoreRoles), (sum, x) => sum | GetRole(x.Key));
            roles[held] = roles.GetValueOrDefault(held) | used;
        }

        return roles;

        static StoreRoles GetRole(Type type)
            => type == typeof(IEventReader) ? StoreRoles.Reader
                : type == typeof(IEventWriter) ? StoreRoles.Writer
                : StoreRoles.Reader | StoreRoles.Writer;
    }

    /// <summary>
    /// All the providers of one collection share the declarations, so a provider built earlier would use the ones it doesn't have.
    /// </summary>
    void RejectLaterDeclarations(IServiceProvider provider) {
        if (provider.GetServices<Declaration>().Count() == _declarationCount) return;

        throw new PersistenceConfigurationException(
            "The service provider doesn't have all the persistence declarations, because AddPersistence was called after building it, or for a copy of its service collection. "
          + "Declare everything before building the provider"
        );
    }

    void ValidateEndpoints(IServiceCollection services, Endpoint[] endpoints) {
        foreach (var key in _declaredKeys) {
            if (endpoints.Any(x => x.Key == key && IsUsed(services, x))) continue;

            throw new PersistenceConfigurationException(
                $"No event store, reader or writer is registered for {StoreEntry.GetDisplayName(key)}, which has persistence declarations. "
              + $"Register one{(key == null ? "" : " with the same key")} using {nameof(ServiceCollectionExtensions.AddEventStore)}, {nameof(ServiceCollectionExtensions.AddEventReaderWriter)}, "
              + $"{nameof(ServiceCollectionExtensions.AddEventReader)} or {nameof(ServiceCollectionExtensions.AddEventWriter)}"
            );
        }
    }

    /// <summary>
    /// The container uses the last registration of a service. If it isn't the one that supplies the bound endpoint,
    /// the operations would silently ignore the declarations.
    /// </summary>
    void RejectDirectRegistrations(IServiceCollection services, Endpoint[] endpoints) {
        // An endpoint that was removed still counts, because its interfaces can be replaced
        foreach (var endpoint in endpoints.Where(x => _declaredKeys.Contains(x.Key))) {
            foreach (var type in endpoint.Interfaces.Keys) RejectDirectRegistration(endpoint.Key, type);

            // A function that returns a store interface also supplies that interface for the default store
            if (endpoint.Held is { } held) RejectDirectRegistration(endpoint.Key, held.StoreType);
        }

        // Stores don't use the other catalog, but the code that gets it from the container would
        if (ServiceCollectionExtensions.FindRegistration(services, null, typeof(PersistenceCatalog)) is { } catalog && catalog != _catalog) {
            throw new PersistenceConfigurationException(
                $"Another {nameof(PersistenceCatalog)} is registered in addition to the declarations made using AddPersistence. "
              + "Remove that registration, and declare everything using AddPersistence"
            );
        }

        return;

        void RejectDirectRegistration(string? key, Type type) {
            var used = ServiceCollectionExtensions.FindRegistration(services, key, type);

            if (used == null || _interfaces.Contains(used)) return;

            throw new PersistenceConfigurationException(
                $"{type.Name} of {StoreEntry.GetDisplayName(key)} is registered directly or using AddAggregateStore, so it would ignore the persistence declarations. "
              + $"Remove that registration, and register the store using {nameof(ServiceCollectionExtensions.AddEventStore)}, {nameof(ServiceCollectionExtensions.AddEventReaderWriter)}, "
              + $"{nameof(ServiceCollectionExtensions.AddEventReader)} or {nameof(ServiceCollectionExtensions.AddEventWriter)}"
            );
        }
    }

    // Interfaces have the registrations used when the endpoint was added
    sealed record Endpoint(string? Key, Dictionary<Type, ServiceDescriptor> Interfaces, HeldStore? Held);

    // Added by each call of AddPersistence
    sealed class Declaration;

    readonly record struct ReplaceableRegistration(ServiceDescriptor Plain, ServiceDescriptor Bound, Action<IServiceCollection>? AddDependencies);
}

/// <summary>
/// Catalog created from the declarations. The application can't register this type, so it can't replace the catalog that the stores use.
/// It also has the roles of the stores created by functions that return a store interface.
/// </summary>
sealed record DeclaredCatalog(PersistenceCatalog Catalog, Dictionary<HeldStore, StoreRoles> Roles);

/// <summary>
/// Creates the catalog before any hosted service starts, so subscriptions find all the stored event types registered.
/// </summary>
sealed class PersistenceCatalogInitializer(IServiceProvider provider) : IHostedLifecycleService {
    public Task StartingAsync(CancellationToken cancellationToken) {
        provider.GetRequiredService<DeclaredCatalog>();

        return Task.CompletedTask;
    }

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StartedAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppingAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StoppedAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
