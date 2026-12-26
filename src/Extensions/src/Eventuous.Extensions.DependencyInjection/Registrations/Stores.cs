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
        public IServiceCollection AddEventReader<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventReader {
            EnsureCanRegister<T>(services, null, typeof(IEventReader));

            services.TryAddSingleton<T>();
            AddReader<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a singleton event reader.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventReader"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventReader<T>(Func<IServiceProvider, T> getService) where T : class, IEventReader {
            EnsureCanRegister<T>(services, getService, typeof(IEventReader));

            services.TryAddSingleton(getService);
            AddReader<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a singleton event writer.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter {
            EnsureCanRegister<T>(services, null, typeof(IEventWriter));

            services.TryAddSingleton<T>();
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a singleton event writer.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventWriter<T>(Func<IServiceProvider, T> getService) where T : class, IEventWriter {
            EnsureCanRegister<T>(services, getService, typeof(IEventWriter));

            services.TryAddSingleton(getService);
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a shared singleton event reader and writer.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReaderWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter, IEventReader {
            EnsureCanRegister<T>(services, null, typeof(IEventReader), typeof(IEventWriter));

            services.TryAddSingleton<T>();
            AddReader<T>(services);
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a shared singleton event reader and writer.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class,
        /// which implements both <see cref="IEventReader"/> and <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventReaderWriter<T>(Func<IServiceProvider, T> getService)
            where T : class, IEventWriter, IEventReader {
            EnsureCanRegister<T>(services, getService, typeof(IEventReader), typeof(IEventWriter));

            services.TryAddSingleton(getService);
            AddReader<T>(services);
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers one singleton as reader, writer, and event store.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/> </typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventStore {
            EnsureCanRegister<T>(services, null, typeof(IEventReader), typeof(IEventWriter), typeof(IEventStore));

            services.TryAddSingleton<T>();
            AddStore<T>(services);

            return services;
        }

        /// <summary>
        /// Registers one singleton as reader, writer, and event store.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class, which implements <see cref="IEventStore"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">A requested interface is already registered, or <typeparamref name="T"/> is already registered in a way that conflicts with this call</exception>
        public IServiceCollection AddEventStore<T>(Func<IServiceProvider, T> getService) where T : class, IEventStore {
            EnsureCanRegister<T>(services, getService, typeof(IEventReader), typeof(IEventWriter), typeof(IEventStore));

            services.TryAddSingleton(getService);
            AddStore<T>(services);

            return services;
        }
    }

    /// <summary>
    /// Checks that the registration takes full effect, so nothing the caller asks for is silently ignored or replaced.
    /// </summary>
    static void EnsureCanRegister<T>(IServiceCollection services, Func<IServiceProvider, T>? getService, params Type[] interfaces) where T : class {
        EnsureNotRegistered(services, typeof(T), interfaces);

        var existing = FindRegistration(services, typeof(T));

        if (existing == null) return;

        // Each interface resolves the store on its own, so they only share it when it's a singleton
        if (existing.Lifetime != ServiceLifetime.Singleton) {
            throw new InvalidOperationException(
                $"{typeof(T)} is already registered as {existing.Lifetime.ToString().ToLowerInvariant()}, but it must be a singleton to be used as an event store, reader, or writer. "
              + "Remove that registration or change its lifetime to singleton."
            );
        }

        // The same factory can be used to register the reader and writer separately
        if (getService != null && !getService.Equals(existing.ImplementationFactory)) {
            throw new InvalidOperationException(
                $"{typeof(T)} is already registered, so the factory for it would be ignored. "
              + "Remove the factory to use the existing registration, or use a different type for each store."
            );
        }
    }

    internal static void EnsureNotRegistered(IServiceCollection services, Type storeType, params Type[] interfaces) {
        var registered = interfaces.Where(type => FindRegistration(services, type) != null).Select(type => type.Name).ToArray();

        if (registered.Length == 0) return;

        throw new InvalidOperationException(
            $"Can't register {storeType} because these services are already registered: {string.Join(", ", registered)}. "
          + "To replace them, remove the existing registrations first. To override only some of them, register those after adding the store."
        );
    }

    // The container uses the last registration
    static ServiceDescriptor? FindRegistration(IServiceCollection services, Type serviceType)
        => services.LastOrDefault(x => x.ServiceType == serviceType && !x.IsKeyedService);

    static void AddReader<T>(IServiceCollection services) where T : class, IEventReader {
        if (EventuousDiagnostics.Enabled) {
            services.AddSingleton(sp => TracedEventReader.Trace(sp.GetRequiredService<T>()));
        }
        else {
            services.AddSingleton(sp => ForwardingEventReader.Wrap(sp.GetRequiredService<T>()));
        }
    }

    static void AddWriter<T>(IServiceCollection services) where T : class, IEventWriter {
        if (EventuousDiagnostics.Enabled) {
            services.AddSingleton(sp => TracedEventWriter.Trace(sp.GetRequiredService<T>()));
        }
        else {
            services.AddSingleton(sp => ForwardingEventWriter.Wrap(sp.GetRequiredService<T>()));
        }
    }

    static void AddStore<T>(IServiceCollection services) where T : class, IEventStore {
        // A store that is already traced must not be wrapped: the wrapper would replace its registration and resolve itself
        if (EventuousDiagnostics.Enabled && typeof(T) != typeof(TracedEventStore)) {
            services.AddSingleton(sp => new TracedEventStore(sp.GetRequiredService<T>()));
            services.AddSingleton<IEventStore>(sp => sp.GetRequiredService<TracedEventStore>());
            services.AddSingleton<IEventReader>(sp => sp.GetRequiredService<TracedEventStore>());
            services.AddSingleton<IEventWriter>(sp => sp.GetRequiredService<TracedEventStore>());
        }
        else {
            services.AddSingleton(sp => ForwardingEventStore.Wrap(sp.GetRequiredService<T>()));
            services.AddSingleton<IEventReader>(sp => ForwardingEventStore.Wrap(sp.GetRequiredService<T>()));
            services.AddSingleton<IEventWriter>(sp => ForwardingEventStore.Wrap(sp.GetRequiredService<T>()));
        }
    }
}
