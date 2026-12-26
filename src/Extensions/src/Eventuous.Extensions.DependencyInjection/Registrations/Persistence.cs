// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Diagnostics.Tracing;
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

        return registrations.Declare(key);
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
    readonly object           _lock         = new();

    // Bound registrations by the plain ones they replaced
    readonly Dictionary<ServiceDescriptor, ServiceDescriptor> _replaced = [];

    // Stores created by functions that return a store interface, by the registration of that interface for the default store
    readonly Dictionary<ServiceDescriptor, HeldStore> _heldStores = [];

    readonly HashSet<ServiceDescriptor> _tracedStores = [];

    // Store types registered by this package, with the function that creates the store if there is one
    readonly Dictionary<ServiceDescriptor, Delegate?> _stores = [];

    // Registrations of store interfaces that supply bound endpoints
    readonly HashSet<ServiceDescriptor> _interfaces = [];

    // Registrations made before the first declaration
    readonly List<ReplaceableRegistration> _replaceable = [];

    PersistenceCatalogBuilder? _builder;
    ServiceDescriptor?         _catalog;

    public bool HasDeclarations => _builder != null;

    /// <summary>
    /// Gets the instance that belongs to the service collection.
    /// </summary>
    public static PersistenceRegistrations For(IServiceCollection services) {
        var existing = services.FirstOrDefault(x => x.ServiceType == typeof(PersistenceRegistrations) && !x.IsKeyedService);

        if (existing?.ImplementationInstance is PersistenceRegistrations registrations) return registrations;

        registrations = new();
        services.AddSingleton(registrations);

        return registrations;
    }

    /// <summary>
    /// Records the roles supplied by a store registration, even when the registration has no effect because the role is already taken.
    /// Must be called after registering the interfaces: the endpoint counts while the registrations used at this point stay in the collection.
    /// </summary>
    public void AddEndpoint(IServiceCollection services, string? key, StoreRoles roles, StoreSource? source, params Type[] interfaces)
        => _endpoints.Add(new(key, roles, interfaces.ToDictionary(x => x, x => ServiceCollectionExtensions.FindRegistration(services, key, x)), source));

    /// <summary>
    /// Adds the catalog under its public type, which the application can register too, and under a private type that the stores use.
    /// </summary>
    public void AddCatalog(IServiceCollection services) {
        _catalog = ServiceDescriptor.Singleton(sp => sp.GetRequiredService<DeclaredCatalog>().Catalog);
        services.AddSingleton(sp => Build(sp, services));
        services.Add(_catalog);
    }

    /// <summary>
    /// Adds the traced store, which the interfaces share.
    /// </summary>
    public void AddTracedStore(IServiceCollection services, ServiceDescriptor descriptor) {
        services.TryAdd(descriptor);
        _tracedStores.Add(descriptor);
    }

    /// <summary>
    /// Removes what remained from a store whose interfaces were removed, otherwise the interfaces of the new store would use the removed one.
    /// Must be called before registering anything for the new store.
    /// </summary>
    public void RemoveUnused(IServiceCollection services, string? key, Type storeType) {
        if (ServiceCollectionExtensions.StoreInterfaces.All(x => ServiceCollectionExtensions.FindRegistration(services, key, x) == null)
         && ServiceCollectionExtensions.FindRegistration(services, key, typeof(TracedEventStore)) is { } traced
         && _tracedStores.Contains(traced)) {
            services.Remove(traced);
        }

        if (ServiceCollectionExtensions.FindRegistration(services, key, storeType) is { } store
         && _stores.ContainsKey(store)
         && !_endpoints.Exists(x => IsRegisteredAs(x.Source?.Store, store) && IsUsed(services, x))) {
            services.Remove(store);
        }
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
        ServiceDescriptor? descriptor = null;

        descriptor = ServiceCollectionExtensions.Describe(
            key,
            sp => {
                // The declarations were validated with the registrations of another provider, and the ones of this provider can have conflicts
                if (GetDeclaredCatalog(sp) is { } declared && !declared.Registrations.Contains(descriptor!)) {
                    throw new PersistenceConfigurationException(
                        $"The registration of {typeof(T).Name} for {StoreEntry.GetDisplayName(key)} was removed from the service collection after building this service provider "
                      + "and before using it for the first time. Resolve a store or start the host before changing the collection"
                    );
                }

                return Bind(sp, key, getEndpoint(sp));
            }
        );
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
    /// Checks if a function isn't used because another call already registered the store type.
    /// The same function for both calls creates the same store, and a store type registered by the application is used on purpose.
    /// </summary>
    public bool IsUnusedFactory(ServiceDescriptor existing, Delegate getService) => _stores.TryGetValue(existing, out var used) && !getService.Equals(used);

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
    public void AddReplaceable(IServiceCollection services, ServiceDescriptor plain, ServiceDescriptor bound, Action<IServiceCollection>? addDependencies = null) {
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

            if (index < 0) continue;

            services[index] = bound;
            _replaced.Add(plain, bound);
            addDependencies?.Invoke(services);
        }

        _replaceable.Clear();
    }

    public LogicalStoreBuilder Declare(string? key) {
        _builder ??= new();
        var store = _builder.Store(key);
        _declaredKeys.Add(key);

        return store;
    }

    /// <summary>
    /// Binds a store, reader or writer to the catalog, or returns it as is when there are no declarations.
    /// It must get the outermost instance, and <typeparamref name="T"/> must be the interface it's registered as.
    /// </summary>
    T Bind<T>(IServiceProvider provider, string? key, T endpoint) where T : class {
        if (GetCatalog(provider) is not { } catalog) return endpoint;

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
        ValidateEndpoints(services);
        RejectDirectRegistrations(services);

        var typeMapper = provider.GetService<ITypeMapper>() ?? TypeMap.Instance;
        var catalog    = CreateCatalog();

        RejectSerializerWithOtherNames();

        if (provider.GetService<StreamNameMap>() is { } streamNameMap) catalog.RejectLegacyMap(streamNameMap);

        return new(catalog, new HashSet<ServiceDescriptor>(services), GetHeldStoreRoles(services));

        void RejectSerializerWithOtherNames() {
            // A store can get a serializer with any lifetime when the container doesn't validate scopes
            using var scope = provider.CreateScope();

            if ((scope.ServiceProvider.GetService<IEventSerializer>() ?? EventSerializer.Current) is IUseTypeMapper serializer) {
                _builder!.RejectOtherNames(typeMapper, serializer.TypeMapper);
            }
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
    bool IsUsed(IServiceCollection services, ServiceDescriptor? descriptor)
        => descriptor != null && (services.Contains(descriptor) || (_replaced.TryGetValue(descriptor, out var bound) && services.Contains(bound)));

    // The first declaration could replace the registration since it was recorded
    bool IsRegisteredAs(ServiceDescriptor? recorded, ServiceDescriptor current)
        => recorded != null && (recorded == current || (_replaced.TryGetValue(recorded, out var bound) && bound == current));

    bool IsUsed(IServiceCollection services, Endpoint endpoint) => endpoint.Interfaces.Values.Any(x => IsUsed(services, x));

    Endpoint[] GetDeclaredEndpoints(IServiceCollection services) => [.. _endpoints.Where(x => _declaredKeys.Contains(x.Key) && IsUsed(services, x))];

    Dictionary<HeldStore, StoreRoles> GetHeldStoreRoles(IServiceCollection services) {
        var roles = new Dictionary<HeldStore, StoreRoles>();

        foreach (var endpoint in _endpoints) {
            if (endpoint.Source?.Held is not { } held) continue;

            var used = endpoint.Interfaces.Where(x => IsUsed(services, x.Value)).Aggregate(default(StoreRoles), (sum, x) => sum | GetRole(x.Key));
            roles[held] = roles.GetValueOrDefault(held) | used;
        }

        return roles;

        static StoreRoles GetRole(Type type)
            => type == typeof(IEventReader) ? StoreRoles.Reader
                : type == typeof(IEventWriter) ? StoreRoles.Writer
                : StoreRoles.Reader | StoreRoles.Writer;
    }

    void ValidateEndpoints(IServiceCollection services) {
        var endpoints = GetDeclaredEndpoints(services);

        foreach (var store in endpoints.GroupBy(x => x.Key)) {
            RejectDuplicates(store, StoreRoles.Reader, typeof(IEventReader), "reader", nameof(ServiceCollectionExtensions.AddEventReader));
            RejectDuplicates(store, StoreRoles.Writer, typeof(IEventWriter), "writer", nameof(ServiceCollectionExtensions.AddEventWriter));
        }

        foreach (var endpoint in endpoints.Where(x => x.Source is { IsUnusedFactory: true })) {
            throw new PersistenceConfigurationException(
                $"The function that creates the event {(endpoint.Roles.HasFlag(StoreRoles.Writer) ? "writer" : "reader")} of {StoreEntry.GetDisplayName(endpoint.Key)} has no effect, "
              + $"because another call already registered {endpoint.Source!.Store!.ServiceType.FullName}. Use {nameof(ServiceCollectionExtensions.AddEventReaderWriter)} for one store. "
              + $"For two stores, use functions that return different types, such as {nameof(IEventReader)} and {nameof(IEventWriter)}, or register them with different keys"
            );
        }

        foreach (var key in _declaredKeys) {
            if (endpoints.Any(x => x.Key == key)) continue;

            throw new PersistenceConfigurationException(
                $"No event store, reader or writer is registered for {StoreEntry.GetDisplayName(key)}, which has persistence declarations. "
              + $"Register one{(key == null ? "" : " with the same key")} using {nameof(ServiceCollectionExtensions.AddEventStore)}, {nameof(ServiceCollectionExtensions.AddEventReaderWriter)}, "
              + $"{nameof(ServiceCollectionExtensions.AddEventReader)} or {nameof(ServiceCollectionExtensions.AddEventWriter)}"
            );
        }

        return;

        void RejectDuplicates(IGrouping<string?, Endpoint> store, StoreRoles role, Type type, string name, string method) {
            if (store.Count(x => x.Roles.HasFlag(role) && IsUsed(services, x.Interfaces[type])) < 2) return;

            throw new PersistenceConfigurationException(
                $"Event {name} is registered more than once for {StoreEntry.GetDisplayName(store.Key)}, which isn't allowed with persistence declarations. "
              + $"Keep one of the {nameof(ServiceCollectionExtensions.AddEventStore)}, {nameof(ServiceCollectionExtensions.AddEventReaderWriter)} "
              + $"or {method} calls"
            );
        }
    }

    /// <summary>
    /// The container uses the last registration of a service. If it isn't the one that supplies the bound endpoint,
    /// the operations would silently ignore the declarations.
    /// </summary>
    void RejectDirectRegistrations(IServiceCollection services) {
        foreach (var endpoint in GetDeclaredEndpoints(services)) {
            foreach (var type in endpoint.Interfaces.Keys) RejectDirectRegistration(endpoint.Key, type);

            // A function that returns a store interface also supplies that interface for the default store
            if (endpoint.Source?.Held is { } held) RejectDirectRegistration(endpoint.Key, held.StoreType);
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

            // A store interface can also be the type that the function of the user returns
            if (used == null || _interfaces.Contains(used) || _stores.ContainsKey(used)) return;

            throw new PersistenceConfigurationException(
                $"{type.Name} of {StoreEntry.GetDisplayName(key)} is registered directly or using AddAggregateStore, so it would ignore the persistence declarations. "
              + $"Remove that registration, and register the store using {nameof(ServiceCollectionExtensions.AddEventStore)}, {nameof(ServiceCollectionExtensions.AddEventReaderWriter)}, "
              + $"{nameof(ServiceCollectionExtensions.AddEventReader)} or {nameof(ServiceCollectionExtensions.AddEventWriter)}"
            );
        }
    }

    // Interfaces have the registrations used when the endpoint was added
    readonly record struct Endpoint(string? Key, StoreRoles Roles, Dictionary<Type, ServiceDescriptor?> Interfaces, StoreSource? Source);

    readonly record struct ReplaceableRegistration(ServiceDescriptor Plain, ServiceDescriptor Bound, Action<IServiceCollection>? AddDependencies);
}

/// <summary>
/// Catalog created from the declarations. The application can't register this type, so it can't replace the catalog that the stores use.
/// It has the registrations that were validated, and the roles of the stores created by functions that return a store interface.
/// </summary>
sealed record DeclaredCatalog(PersistenceCatalog Catalog, HashSet<ServiceDescriptor> Registrations, Dictionary<HeldStore, StoreRoles> Roles);

/// <summary>
/// Store behind the interfaces of one registration call.
/// </summary>
/// <param name="Store">Registration of the store type</param>
/// <param name="Held">Store created by a function that returns a store interface for the default store</param>
/// <param name="IsUnusedFactory">True if the function of this call isn't used, because another call already registered the store type</param>
sealed record StoreSource(ServiceDescriptor? Store, HeldStore? Held, bool IsUnusedFactory);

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
