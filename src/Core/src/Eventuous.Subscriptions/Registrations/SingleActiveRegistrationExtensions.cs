// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Reflection;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.SingleActive;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

// ReSharper disable CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

[PublicAPI]
public static class SingleActiveRegistrationExtensions {
    /// <summary>
    /// Fallback group name when the entry assembly is null (for example in test hosts).
    /// </summary>
    public const string DefaultGroupNameFallback = "eventuous";

    extension(IServiceCollection services) {
        /// <summary>
        /// Registers one single-active group under the default group name (the entry assembly name).
        /// Subscriptions embedded via <c>ap.AddSubscription</c> are started only by the instance holding
        /// the group lease; top-level <c>AddSubscription</c> calls are never gated.
        /// </summary>
        public IServiceCollection AddSingleActiveSubscriptions(Action<SingleActiveBuilder> configure)
            => services.AddSingleActiveSubscriptions(DefaultGroupName(), configure);

        /// <summary>
        /// Registers one single-active group under an explicit name. Use a name when registering
        /// multiple groups, or to control the lease id explicitly.
        /// </summary>
        public IServiceCollection AddSingleActiveSubscriptions(string groupName, Action<SingleActiveBuilder> configure) {
            Ensure.NotNull(configure);
            Ensure.NotNull(services);
            EnsureUniqueGroupName(services, groupName);
            var builder = new SingleActiveBuilder(services, groupName);

            configure(builder);
            RegisterGroup(services, builder);

            return services;
        }

        /// <summary>
        /// Registers the process-wide default lease provider, with the same semantics as
        /// <c>AddCheckpointStore</c>: a global default that a group can override via
        /// <c>ap.UseLeaseProvider(...)</c>. Starting a group with no lease provider configured fails loudly.
        /// </summary>
        public IServiceCollection AddLeaseProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
            where T : class, ILeaseProvider {
            services.AddSingleton<T>();

            return services.AddSingleton<ILeaseProvider>(sp => sp.GetRequiredService<T>());
        }

        /// <summary>Registers the process-wide default lease provider with a factory, mirroring <c>AddCheckpointStore</c>.</summary>
        public IServiceCollection AddLeaseProvider<T>(Func<IServiceProvider, T> getProvider) where T : class, ILeaseProvider {
            services.AddSingleton(getProvider);

            return services.AddSingleton<ILeaseProvider>(sp => sp.GetRequiredService<T>());
        }
    }

    static void EnsureUniqueGroupName(IServiceCollection services, string groupName) {
        Ensure.NotEmptyString(groupName);

        if (services.Any(d => d.ServiceType == typeof(SingleActiveGroup) && Equals(d.ServiceKey, groupName))) {
            throw new InvalidOperationException(
                $"An single-active group named '{groupName}' is already registered. " +
                "Group names must be unique within a process because each group drives one lease. " +
                "Use the AddSingleActiveSubscriptions(groupName, configure) overload with an explicit, unique group name."
            );
        }
    }

    static void RegisterGroup(IServiceCollection services, SingleActiveBuilder builder) {
        SubscriptionRegistrationExtensions.TryAddSubscriptionHealthCheck(services);

        services.AddKeyedSingleton(builder.GroupName, builder.Group);

        services.AddSingleton<IHostedService>(
            sp => new SingleActiveHostedService(
                builder.Group,
                sp,
                sp.GetService<ISubscriptionHealth>(),
                sp.GetService<ILoggerFactory>()
            )
        );
    }

    internal static string DefaultGroupName() => Assembly.GetEntryAssembly()?.GetName().Name ?? DefaultGroupNameFallback;
}
