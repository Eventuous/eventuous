// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.Leasing;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// ReSharper disable CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

[PublicAPI]
public static class ActivePassiveRegistrationExtensions {
    /// <summary>
    /// Fallback group name when the entry assembly is null (for example in test hosts).
    /// </summary>
    public const string DefaultGroupNameFallback = "eventuous";

    extension(IServiceCollection services) {
        /// <summary>
        /// Registers one active-passive group under the default group name (the entry assembly name).
        /// Subscriptions embedded via <c>ap.AddSubscription</c> are started only by the instance holding
        /// the group lease; top-level <c>AddSubscription</c> calls are never gated.
        /// </summary>
        public IServiceCollection AddActivePassiveSubscriptions(Action<ActivePassiveBuilder> configure)
            => services.AddActivePassiveSubscriptions(DefaultGroupName(), configure);

        /// <summary>
        /// Registers one active-passive group under an explicit name. Use a name when registering
        /// multiple groups, or to control the lease id explicitly.
        /// </summary>
        public IServiceCollection AddActivePassiveSubscriptions(string groupName, Action<ActivePassiveBuilder> configure) {
            Ensure.NotNull(configure);
            Ensure.NotNull(services);
            EnsureUniqueGroupName(services, groupName);
            var builder = new ActivePassiveBuilder(services, groupName);

            configure(builder);
            RegisterGroup(services, builder);

            return services;
        }

        /// <summary>
        /// Registers the process-wide default lease store, with the same semantics as
        /// <c>AddCheckpointStore</c>: a global default that a group can override via
        /// <c>ap.UseLeaseStore(...)</c>. Starting a group with no lease store configured fails loudly.
        /// </summary>
        public IServiceCollection AddLeaseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
            where T : class, ILeaseStore {
            services.AddSingleton<T>();

            return services.AddSingleton<ILeaseStore>(sp => sp.GetRequiredService<T>());
        }

        /// <summary>Registers the process-wide default lease store with a factory, mirroring <c>AddCheckpointStore</c>.</summary>
        public IServiceCollection AddLeaseStore<T>(Func<IServiceProvider, T> getStore) where T : class, ILeaseStore {
            services.AddSingleton(getStore);

            return services.AddSingleton<ILeaseStore>(sp => sp.GetRequiredService<T>());
        }
    }

    static void EnsureUniqueGroupName(IServiceCollection services, string groupName) {
        Ensure.NotEmptyString(groupName);

        if (services.Any(d => d.ServiceType == typeof(ActivePassiveGroup) && Equals(d.ServiceKey, groupName))) {
            throw new InvalidOperationException(
                $"An active-passive group named '{groupName}' is already registered. " +
                "Group names must be unique within a process because each group drives one lease. " +
                "Use the AddActivePassiveSubscriptions(groupName, configure) overload with an explicit, unique group name."
            );
        }
    }

    static void RegisterGroup(IServiceCollection services, ActivePassiveBuilder builder) {
        SubscriptionRegistrationExtensions.TryAddSubscriptionHealthCheck(services);

        services.AddKeyedSingleton(builder.GroupName, builder.Group);

        services.AddSingleton<IHostedService>(
            sp => new ActivePassiveHostedService(
                builder.Group,
                sp,
                sp.GetService<ISubscriptionHealth>(),
                sp.GetService<ILoggerFactory>()
            )
        );
    }

    internal static string DefaultGroupName() => Assembly.GetEntryAssembly()?.GetName().Name ?? DefaultGroupNameFallback;
}
