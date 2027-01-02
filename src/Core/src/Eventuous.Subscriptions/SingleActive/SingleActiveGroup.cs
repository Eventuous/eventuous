// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Subscriptions.SingleActive;

/// <summary>
/// One single-active group: a named set of subscription resolvers that are started together by the
/// instance holding the group's lease. Subscriptions join a group only by being embedded in an
/// <c>AddSingleActiveSubscriptions</c> lambda; top-level <c>AddSubscription</c> calls are never gated.
/// </summary>
[PublicAPI]
public sealed class SingleActiveGroup(string groupName) {
    public string GroupName { get; } = groupName;

    readonly List<Func<IServiceProvider, IMessageSubscription>> _resolvers = [];

    bool _isActive;

    /// <summary>
    /// True while this instance holds the group lease and runs the group's subscriptions. Written by
    /// the group hosted service and read by metric measures on another thread, so access is volatile.
    /// </summary>
    public bool IsActive => Volatile.Read(ref _isActive);

    internal void MarkActive()   => Volatile.Write(ref _isActive, true);
    internal void MarkInactive() => Volatile.Write(ref _isActive, false);

    internal void AddResolver(Func<IServiceProvider, IMessageSubscription> resolver) => _resolvers.Add(resolver);

    internal IReadOnlyList<Func<IServiceProvider, IMessageSubscription>> Resolvers => _resolvers;
}
