// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Registrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eventuous.Subscriptions.Leasing;

/// <summary>
/// Builder for one active-passive group, used inside the <c>AddActivePassiveSubscriptions</c> lambda.
/// Subscriptions added here run only on the instance holding the group's lease; the lease store is
/// configured globally via <c>AddLeaseStore</c>, overridable per group.
/// </summary>
[PublicAPI]
public class ActivePassiveBuilder(IServiceCollection services, string groupName) {
    public string             GroupName { get; } = groupName;
    public IServiceCollection Services  { get; } = services;

    internal ActivePassiveGroup Group { get; } = new(groupName);

    /// <summary>Overrides the globally registered lease store for this group, keyed by the group name.</summary>
    public ActivePassiveBuilder UseLeaseStore<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
        where T : class, ILeaseStore {
        Services.TryAddKeyedSingleton<T>(GroupName);
        Services.TryAddKeyedSingleton<ILeaseStore>(GroupName, (sp, key) => sp.GetRequiredKeyedService<T>(key));

        return this;
    }

    /// <summary>
    /// Overrides the globally registered lease store for this group with a factory.
    /// </summary>
    public ActivePassiveBuilder UseLeaseStore<T>(Func<IServiceProvider, T> factory) where T : class, ILeaseStore {
        Services.TryAddKeyedSingleton<ILeaseStore>(GroupName, (sp, _) => factory(sp));

        return this;
    }

    /// <summary>
    /// Configures the group options (lease duration, renew and retry intervals) as named options
    /// keyed by the group name.
    /// </summary>
    public ActivePassiveBuilder Configure(Action<ActivePassiveOptions> configure) {
        Services.Configure(GroupName, configure);

        return this;
    }

    /// <summary>
    /// Adds a subscription to the group. Uses the same <see cref="SubscriptionBuilder{T,TOptions}"/> API as the
    /// top-level <c>AddSubscription</c>, but the subscription gets no hosted service of its own — it is started
    /// and stopped by the group hosted service, only while this instance holds the group lease.
    /// </summary>
    public ActivePassiveBuilder AddSubscription<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
            string                                   subscriptionId,
            Action<SubscriptionBuilder<T, TOptions>> configureSubscription
        ) where T : EventSubscription<TOptions> where TOptions : SubscriptionOptions {
        SubscriptionRegistrationExtensions.AddSubscriptionToGroup(Services, Group, subscriptionId, configureSubscription);

        return this;
    }
}
