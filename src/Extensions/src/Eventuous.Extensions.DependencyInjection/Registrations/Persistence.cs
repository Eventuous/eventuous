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
    readonly Dictionary<ServiceDescriptor, Delegate?> _stores          = [];
    readonly List<UnusedFactory>                      _unusedFactories = [];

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
    public void AddEndpoint(IServiceCollection services, string? key, StoreRoles roles, params Type[] interfaces)
        => _endpoints.Add(new(key, roles, interfaces.ToDictionary(x => x, x => ServiceCollectionExtensions.FindRegistration(services, key, x))));

    /// <summary>
    /// Adds the catalog under its public type, which the application can register too, and under a private type that the stores use.
    /// </summary>
    public void AddCatalog(IServiceCollection services) {
        _catalog = ServiceDescriptor.Singleton(sp => sp.GetRequiredService<DeclaredCatalog>().Catalog);
        services.AddSingleton(sp => new DeclaredCatalog(Build(sp, services)));
        services.Add(_catalog);
    }

    /// <summary>
    /// Adds the traced store, which the interfaces share. The one that remained from a removed store is replaced,
    /// otherwise the interfaces of the new store would use the removed one.
    /// </summary>
    public void AddTracedStore(IServiceCollection services, string? key, ServiceDescriptor descriptor) {
        Type[] interfaces = [typeof(IEventStore), typeof(IEventReader), typeof(IEventWriter)];

        if (interfaces.All(x => ServiceCollectionExtensions.FindRegistration(services, key, x) == null)
         && ServiceCollectionExtensions.FindRegistration(services, key, descriptor.ServiceType) is { } existing
         && _tracedStores.Contains(existing)) {
            services.Remove(existing);
        }

        services.TryAdd(descriptor);
        _tracedStores.Add(descriptor);
    }

    /// <summary>
    /// Adds the registration of a store interface that supplies a bound endpoint.
    /// </summary>
    public void AddInterface(IServiceCollection services, ServiceDescriptor descriptor) {
        services.Add(descriptor);
        _interfaces.Add(descriptor);
    }

    /// <summary>
    /// Adds the registration of a store interface that supplies a bound endpoint, unless the interface is already registered.
    /// </summary>
    public void TryAddInterface(IServiceCollection services, ServiceDescriptor descriptor) {
        services.TryAdd(descriptor);
        _interfaces.Add(descriptor);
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
    /// Records a function that isn't used because another call already registered the store type.
    /// The same function for both calls creates the same store, and a store type registered by the application is used on purpose.
    /// </summary>
    public void RecordUnusedFactory(string? key, StoreRoles roles, ServiceDescriptor existing, Delegate getService) {
        if (_stores.TryGetValue(existing, out var used) && !getService.Equals(used)) _unusedFactories.Add(new(key, roles, existing));
    }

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
    public T Bind<T>(IServiceProvider provider, string? key, T endpoint) where T : class {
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
    public PersistenceCatalog Build(IServiceProvider provider, IServiceCollection services) {
        ValidateEndpoints(services);
        RejectDirectRegistrations(services);

        var typeMapper = provider.GetService<ITypeMapper>() ?? TypeMap.Instance;
        var catalog    = CreateCatalog();

        if (GetSerializer() is IUseTypeMapper serializer) _builder!.RejectOtherNames(typeMapper, serializer.TypeMapper);

        if (provider.GetService<StreamNameMap>() is { } streamNameMap) catalog.RejectLegacyMap(streamNameMap);

        return catalog;

        // Stores are singletons, so they can't use a serializer with another lifetime
        IEventSerializer? GetSerializer()
            => ServiceCollectionExtensions.FindRegistration(services, null, typeof(IEventSerializer)) is { Lifetime: ServiceLifetime.Singleton }
                ? provider.GetService<IEventSerializer>()
                : EventSerializer.Current;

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
    PersistenceCatalog? GetCatalog(IServiceProvider provider) => HasDeclarations ? provider.GetService<DeclaredCatalog>()?.Catalog : null;

    // The application can remove a store to register another one
    bool IsUsed(IServiceCollection services, ServiceDescriptor? descriptor)
        => descriptor != null && (services.Contains(descriptor) || (_replaced.TryGetValue(descriptor, out var bound) && services.Contains(bound)));

    Endpoint[] GetDeclaredEndpoints(IServiceCollection services)
        => [.. _endpoints.Where(x => _declaredKeys.Contains(x.Key) && x.Interfaces.Values.Any(d => IsUsed(services, d)))];

    void ValidateEndpoints(IServiceCollection services) {
        var endpoints = GetDeclaredEndpoints(services);

        foreach (var store in endpoints.GroupBy(x => x.Key)) {
            RejectDuplicates(store, StoreRoles.Reader, typeof(IEventReader), "reader", nameof(ServiceCollectionExtensions.AddEventReader));
            RejectDuplicates(store, StoreRoles.Writer, typeof(IEventWriter), "writer", nameof(ServiceCollectionExtensions.AddEventWriter));
        }

        foreach (var factory in _unusedFactories.Where(x => _declaredKeys.Contains(x.Key) && IsUsed(services, x.Existing))) {
            throw new PersistenceConfigurationException(
                $"The function that creates the event {(factory.Roles.HasFlag(StoreRoles.Writer) ? "writer" : "reader")} of {StoreEntry.GetDisplayName(factory.Key)} has no effect, "
              + $"because another call already registered {factory.Existing.ServiceType.FullName}. Use {nameof(ServiceCollectionExtensions.AddEventReaderWriter)} for one store. "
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
        }

        // A function that returns a store interface also supplies that interface for the default store
        if (_declaredKeys.Contains(null)) {
            foreach (var descriptor in _heldStores.Keys.Where(services.Contains)) RejectDirectRegistration(null, descriptor.ServiceType);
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
    readonly record struct Endpoint(string? Key, StoreRoles Roles, Dictionary<Type, ServiceDescriptor?> Interfaces);

    readonly record struct UnusedFactory(string? Key, StoreRoles Roles, ServiceDescriptor Existing);

    readonly record struct ReplaceableRegistration(ServiceDescriptor Plain, ServiceDescriptor Bound, Action<IServiceCollection>? AddDependencies);
}

/// <summary>
/// Catalog created from the declarations. The application can't register this type, so it can't replace the catalog that the stores use.
/// </summary>
sealed record DeclaredCatalog(PersistenceCatalog Catalog);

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
