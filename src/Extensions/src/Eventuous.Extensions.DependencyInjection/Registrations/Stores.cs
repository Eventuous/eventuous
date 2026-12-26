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
        public IServiceCollection AddEventReader<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventReader {
            if (!NeedsStore<T>(services, typeof(IEventReader))) return services;

            services.TryAddSingleton<T>();
            AddReader<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a singleton event reader, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventReader"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReader<T>(Func<IServiceProvider, T> getService) where T : class, IEventReader {
            if (!NeedsStore<T>(services, typeof(IEventReader))) return services;

            services.TryAddSingleton(getService);
            AddReader<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a singleton event writer, preserving existing registrations.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter {
            if (!NeedsStore<T>(services, typeof(IEventWriter))) return services;

            services.TryAddSingleton<T>();
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a singleton event writer, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventWriter<T>(Func<IServiceProvider, T> getService) where T : class, IEventWriter {
            if (!NeedsStore<T>(services, typeof(IEventWriter))) return services;

            services.TryAddSingleton(getService);
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a shared singleton event reader and writer, preserving existing registrations.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/> and <see cref="IEventReader"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReaderWriter<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventWriter, IEventReader {
            if (!NeedsStore<T>(services, typeof(IEventReader), typeof(IEventWriter))) return services;

            services.TryAddSingleton<T>();
            AddReader<T>(services);
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers a shared singleton event reader and writer, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class,
        /// which implements both <see cref="IEventReader"/> and <see cref="IEventWriter"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventWriter"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventReaderWriter<T>(Func<IServiceProvider, T> getService)
            where T : class, IEventWriter, IEventReader {
            if (!NeedsStore<T>(services, typeof(IEventReader), typeof(IEventWriter))) return services;

            services.TryAddSingleton(getService);
            AddReader<T>(services);
            AddWriter<T>(services);

            return services;
        }

        /// <summary>
        /// Registers one singleton as reader, writer, and event store, preserving existing registrations.
        /// </summary>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/> </typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>() where T : class, IEventStore {
            if (!NeedsStore<T>(services, typeof(IEventReader), typeof(IEventWriter), typeof(IEventStore))) return services;

            services.TryAddSingleton<T>();
            AddStore<T>(services);

            return services;
        }

        /// <summary>
        /// Registers one singleton as reader, writer, and event store, preserving existing registrations.
        /// </summary>
        /// <param name="getService">Function to create an instance of the class, which implements <see cref="IEventStore"/></param>
        /// <typeparam name="T">Implementation of <see cref="IEventStore"/></typeparam>
        /// <returns></returns>
        /// <exception cref="InvalidOperationException">The store is needed, but <typeparamref name="T"/> is already registered as scoped or transient</exception>
        public IServiceCollection AddEventStore<T>(Func<IServiceProvider, T> getService) where T : class, IEventStore {
            if (!NeedsStore<T>(services, typeof(IEventReader), typeof(IEventWriter), typeof(IEventStore))) return services;

            services.TryAddSingleton(getService);
            AddStore<T>(services);

            return services;
        }
    }

    /// <summary>
    /// Checks if any of the requested interfaces isn't registered yet. When all of them are, the store must not be registered either:
    /// nothing would use it, but the container would validate it, and later registrations of the same type would pick it up.
    /// </summary>
    static bool NeedsStore<T>(IServiceCollection services, params Type[] interfaces) where T : class {
        if (interfaces.All(type => FindRegistration(services, type) != null)) return false;

        var existing = FindRegistration(services, typeof(T));

        // Each interface resolves the store on its own, so they only share it when it's a singleton
        return existing is null or { Lifetime: ServiceLifetime.Singleton }
            ? true
            : throw new InvalidOperationException(
                $"{typeof(T)} is already registered as {existing.Lifetime.ToString().ToLowerInvariant()}, but it must be a singleton to be used as an event store, reader, or writer. "
              + "Remove that registration or change its lifetime to singleton."
            );
    }

    // The container uses the last registration
    static ServiceDescriptor? FindRegistration(IServiceCollection services, Type serviceType)
        => services.LastOrDefault(x => x.ServiceType == serviceType && !x.IsKeyedService);

    static void AddReader<T>(IServiceCollection services) where T : class, IEventReader {
        if (EventuousDiagnostics.Enabled) {
            services.TryAddSingleton(sp => TracedEventReader.Trace(sp.GetRequiredService<T>()));
        }
        else {
            services.TryAddSingleton(sp => ForwardingEventReader.Wrap(sp.GetRequiredService<T>()));
        }
    }

    static void AddWriter<T>(IServiceCollection services) where T : class, IEventWriter {
        if (EventuousDiagnostics.Enabled) {
            services.TryAddSingleton(sp => TracedEventWriter.Trace(sp.GetRequiredService<T>()));
        }
        else {
            services.TryAddSingleton(sp => ForwardingEventWriter.Wrap(sp.GetRequiredService<T>()));
        }
    }

    static void AddStore<T>(IServiceCollection services) where T : class, IEventStore {
        if (EventuousDiagnostics.Enabled) {
            services.TryAddSingleton(sp => new TracedEventStore(sp.GetRequiredService<T>()));
            services.TryAddSingleton<IEventStore>(sp => sp.GetRequiredService<TracedEventStore>());
            services.TryAddSingleton<IEventReader>(sp => sp.GetRequiredService<TracedEventStore>());
            services.TryAddSingleton<IEventWriter>(sp => sp.GetRequiredService<TracedEventStore>());
        }
        else {
            services.TryAddSingleton(sp => ForwardingEventStore.Wrap(sp.GetRequiredService<T>()));
            services.TryAddSingleton<IEventReader>(sp => ForwardingEventStore.Wrap(sp.GetRequiredService<T>()));
            services.TryAddSingleton<IEventWriter>(sp => ForwardingEventStore.Wrap(sp.GetRequiredService<T>()));
        }
    }
}
