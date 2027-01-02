namespace Eventuous.Subscriptions;

public enum DropReason {
    ServerError       = 1,
    SubscriptionError = 2,

    /// <summary>
    /// The subscription itself terminated — the supervisor loop is gone and will not retry. Reported
    /// through <see cref="OnDropped"/> after the subscription's own teardown, as the session retires,
    /// so holders (e.g. a single-active group) only ever react to a fully stopped subscription.
    /// </summary>
    Terminal          = 3
}
