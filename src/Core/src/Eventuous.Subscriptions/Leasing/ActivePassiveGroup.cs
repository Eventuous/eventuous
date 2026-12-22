// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.Leasing;

/// <summary>
/// One active-passive group: a named set of subscription resolvers that are started together by the
/// instance holding the group's lease. Subscriptions join a group only by being embedded in an
/// <c>AddActivePassiveSubscriptions</c> lambda; top-level <c>AddSubscription</c> calls are never gated.
/// </summary>
[PublicAPI]
public sealed class ActivePassiveGroup(string groupName) {
    public string GroupName { get; } = groupName;

    readonly List<Func<IServiceProvider, IMessageSubscription>> _resolvers = [];

    internal void AddResolver(Func<IServiceProvider, IMessageSubscription> resolver) => _resolvers.Add(resolver);

    internal IReadOnlyList<Func<IServiceProvider, IMessageSubscription>> Resolvers => _resolvers;
}
