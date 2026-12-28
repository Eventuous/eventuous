// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Subscriptions.Registrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Eventuous.Subscriptions.SingleActive;

/// <summary>
/// Builder for one single-active group, used inside the <c>AddSingleActiveSubscriptions</c> lambda.
/// Subscriptions added here run only on the instance holding the group's lease; the lease provider is
/// configured globally via <c>AddLeaseProvider</c>, overridable per group.
/// </summary>
[PublicAPI]
public class SingleActiveBuilder(IServiceCollection services, string groupName) {
    public string             GroupName { get; } = groupName;
    public IServiceCollection Services  { get; } = services;

    internal SingleActiveGroup Group { get; } = new(groupName);

    /// <summary>Overrides the globally registered lease provider for this group, keyed by the group name.</summary>
    public SingleActiveBuilder UseLeaseProvider<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T>()
        where T : class, ILeaseProvider {
        Services.TryAddKeyedSingleton<T>(GroupName);
        Services.TryAddKeyedSingleton<ILeaseProvider>(GroupName, (sp, key) => sp.GetRequiredKeyedService<T>(key));

        return this;
    }

    /// <summary>
    /// Overrides the globally registered lease provider for this group with a factory.
    /// </summary>
    public SingleActiveBuilder UseLeaseProvider<T>(Func<IServiceProvider, T> factory) where T : class, ILeaseProvider {
        Services.TryAddKeyedSingleton<ILeaseProvider>(GroupName, (sp, _) => factory(sp));

        return this;
    }

    /// <summary>
    /// Adds a subscription to the group. Uses the same <see cref="SubscriptionBuilder{T,TOptions}"/> API as the
    /// top-level <c>AddSubscription</c>, but the subscription gets no hosted service of its own — it is started
    /// and stopped by the group hosted service, only while this instance holds the group lease.
    /// </summary>
    public SingleActiveBuilder AddSubscription<[DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicConstructors)] T, [DynamicallyAccessedMembers(DynamicallyAccessedMemberTypes.PublicParameterlessConstructor)] TOptions>(
            string                                   subscriptionId,
            Action<SubscriptionBuilder<T, TOptions>> configureSubscription
        ) where T : EventSubscription<TOptions> where TOptions : SubscriptionOptions {
        SubscriptionRegistrationExtensions.AddSubscriptionToGroup(Services, Group, subscriptionId, configureSubscription);

        return this;
    }
}
