// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

// ReSharper disable CheckNamespace

using Eventuous.Diagnostics;

namespace Microsoft.Extensions.DependencyInjection;

public static partial class ServiceCollectionExtensions {
    /// <param name="services"></param>
    extension(IServiceCollection services) {
        /// <summary>
        /// Registers the application service in the container. The service gets the persistence declarations added by <c>AddPersistence</c>.
        /// </summary>
        /// <remarks>
        /// With persistence declarations, the service is created by <see cref="ActivatorUtilities"/>,
        /// so its dependencies aren't checked when the service provider is built. Creating a service fails if it has two constructors
        /// with the same parameter types in a different order. Use <see cref="ActivatorUtilitiesConstructorAttribute"/> to select one of them.
        /// </remarks>
        /// <typeparam name="T"></typeparam>
        /// <typeparam name="TState"></typeparam>
        /// <returns></returns>
        public IServiceCollection AddCommandService<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T, TState>()
            where T : class, ICommandService<TState>
            where TState : State<TState>, new() {
            PersistenceRegistrations.For(services).AddCommandService<T>(services);

            if (EventuousDiagnostics.Enabled) {
                services.AddSingleton(sp => TracedCommandService<TState>.Trace(sp.GetRequiredService<T>()));
            }
            else {
                services.AddSingleton<ICommandService<TState>>(sp => sp.GetRequiredService<T>());
            }

            return services;
        }

        /// <summary>
        /// Registers the application service in the container. The service gets the persistence declarations added by <c>AddPersistence</c>.
        /// </summary>
        /// <param name="getService">Function to create an app service instance</param>
        /// <typeparam name="T"></typeparam>
        /// <typeparam name="TState"></typeparam>
        /// <returns></returns>
        public IServiceCollection AddCommandService<T, TState>(Func<IServiceProvider, T> getService)
            where T : class, ICommandService<TState> where TState : State<TState>, new() {
            var persistence = PersistenceRegistrations.For(services);
            services.AddSingleton(sp => persistence.BindService(sp, getService(sp)));

            if (EventuousDiagnostics.Enabled) {
                services.AddSingleton(sp => TracedCommandService<TState>.Trace(sp.GetRequiredService<T>()));
            }
            else {
                services.AddSingleton<ICommandService<TState>>(sp => sp.GetRequiredService<T>());
            }

            return services;
        }
    }
}
