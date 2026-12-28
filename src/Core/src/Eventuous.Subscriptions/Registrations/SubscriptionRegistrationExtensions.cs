// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Diagnostics;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.SingleActive;
using Eventuous.Subscriptions.Registrations;
using Microsoft.Extensions.Hosting;

// ReSharper disable CheckNamespace
namespace Microsoft.Extensions.DependencyInjection;

using Extensions;
using Diagnostics.HealthChecks;
using Logging;
using System.Diagnostics.CodeAnalysis;

[PublicAPI]
public static class SubscriptionRegistrationExtensions {
    /// <summary>
    /// Adds a health check for subscriptions. All subscriptions will be monitored by one check.
    /// </summary>
    /// <param name="builder">Health checks builder</param>
    /// <param name="checkName">Name of the health check</param>
    /// <param name="failureStatus">Health status for unhealthy subscriptions</param>
    /// <param name="tags">Health check tags list</param>
    /// <returns></returns>
    public static IHealthChecksBuilder AddSubscriptionsHealthCheck(
            this IHealthChecksBuilder builder,
            string                    checkName,
            HealthStatus?             failureStatus,
            string[]                  tags
        ) {
        TryAddSubscriptionHealthCheck(builder.Services);

        return builder.AddCheck<SubscriptionHealthCheck>(checkName, failureStatus, tags);
    }

    extension(IServiceCollection services) {
        public IServiceCollection AddCheckpointStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
            where T : class, ICheckpointStore {
            services.AddSingleton<T>();

            return AddCheckpointStoreInternal<T>(services);
        }

        public IServiceCollection AddCheckpointStore<T>(Func<IServiceProvider, T> getStore)
            where T : class, ICheckpointStore {
            services.AddSingleton(getStore);

            return AddCheckpointStoreInternal<T>(services);
        }

        public IServiceCollection AddSubscription<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
                string                                   subscriptionId,
                Action<SubscriptionBuilder<T, TOptions>> configureSubscription
            ) where T : EventSubscription<TOptions> where TOptions : SubscriptionOptions {
            var builder = AddSubscriptionCore<T, TOptions>(services, subscriptionId, configureSubscription);
            RegisterSubscriptionServices(services, builder);

            // Top-level subscriptions always get their own hosted service. Single-active gating
            // applies only to subscriptions embedded in an AddSingleActiveSubscriptions group (see
            // AddSubscriptionToGroup), so queue-based integration subscriptions keep running as
            // competing consumers on every instance.
            services.AddSingleton<IHostedService, SubscriptionHostedService>(
                sp => new(builder.ResolveSubscription(sp), sp.GetService<ISubscriptionHealth>(), sp.GetService<ILoggerFactory>())
            );

            return services;
        }
    }

    /// <summary>
    /// Registers a subscription into a specific single-active group. The subscription gets no hosted
    /// service of its own — it is started and stopped by the group hosted service, only while the
    /// group lease is held.
    /// </summary>
    internal static IServiceCollection AddSubscriptionToGroup<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
            IServiceCollection                     services,
            SingleActiveGroup                     group,
            string                                 subscriptionId,
            Action<SubscriptionBuilder<T, TOptions>> configureSubscription
        ) where T : EventSubscription<TOptions> where TOptions : SubscriptionOptions {
        var builder = AddSubscriptionCore(services, subscriptionId, configureSubscription);
        RegisterSubscriptionServices(services, builder, group.GroupName);
        group.AddResolver(sp => builder.ResolveSubscription(sp));

        return services;
    }

    static SubscriptionBuilder<T, TOptions> AddSubscriptionCore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
            IServiceCollection                     services,
            string                                 subscriptionId,
            Action<SubscriptionBuilder<T, TOptions>> configureSubscription
        ) where T : EventSubscription<TOptions> where TOptions : SubscriptionOptions {
        Ensure.NotNull(configureSubscription);
        var builder = new SubscriptionBuilder<T, TOptions>(Ensure.NotNull(services), Ensure.NotEmptyString(subscriptionId));
        configureSubscription(builder);

        return builder;
    }

    static void RegisterSubscriptionServices<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
            IServiceCollection               services,
            SubscriptionBuilder<T, TOptions> builder,
            string?                          groupName = null
        ) where T : EventSubscription<TOptions> where TOptions : SubscriptionOptions {
        TryAddSubscriptionHealthCheck(services);

        if (typeof(IMeasuredSubscription).IsAssignableFrom(typeof(T))) services.AddSingleton(sp => GetEndOfStream(sp, builder, groupName));

        services
            .AddSubscriptionBuilder(builder)
            .AddSingleton(sp => builder.ResolveSubscription(sp));

        return;

        static GetSubscriptionEndOfStream GetEndOfStream(IServiceProvider sp, SubscriptionBuilder<T, TOptions> b, string? groupName) {
            var resolved     = b.ResolveSubscription(sp);
            var subscription = (IMeasuredSubscription)resolved;
            var measure      = subscription.GetMeasure();

            // Group subscriptions gate per subscription, so they cannot share a deduplicated source
            // read: one demoted group's Invalid must not poison another group's shared tail read, and
            // an active group's read must not leak into a demoted one.
            if (groupName != null) return GateMeasureOnActiveGroup(sp, measure, groupName);

            return subscription.EndOfStreamSourceKey is { } key
                ? new RegisteredSubscriptionMeasure(resolved.SubscriptionId, key, measure).GetEndOfStream
                : measure;
        }

        static GetSubscriptionEndOfStream GateMeasureOnActiveGroup(IServiceProvider sp, GetSubscriptionEndOfStream measure, string groupName) {
            var group = sp.GetRequiredKeyedService<SingleActiveGroup>(groupName);

            // default(EndOfStream) has a null subscription ID, which SubscriptionMetrics.ReadEndOfStream
            // recognises as the inactivity signal. EndOfStream.Invalid is reserved for provider read
            // failures so those preserve the last-known tail instead of evicting it.
            return ct => group.IsActive ? measure(ct) : ValueTask.FromResult(default(EndOfStream));
        }
    }

    internal static void TryAddSubscriptionHealthCheck(IServiceCollection services) {
        services.TryAddSingleton<SubscriptionHealthCheck>();
        services.TryAddSingleton<ISubscriptionHealth>(sp => sp.GetRequiredService<SubscriptionHealthCheck>());
    }

    static IServiceCollection AddCheckpointStoreInternal<T>(IServiceCollection services) where T : class, ICheckpointStore {
        return EventuousDiagnostics.Enabled
            ? services.AddSingleton<ICheckpointStore>(sp => new MeasuredCheckpointStore(sp.GetRequiredService<T>()))
            : services.AddSingleton<ICheckpointStore>(sp => sp.GetRequiredService<T>());
    }
}
