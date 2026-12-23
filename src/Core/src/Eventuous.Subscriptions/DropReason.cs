namespace Eventuous.Subscriptions;

public enum DropReason {
    ServerError       = 1,
    SubscriptionError = 2,

    /// <summary>
    /// The subscription itself terminated — the supervisor loop is gone and will not retry. Reported
    /// through <see cref="OnDropped"/> like any other drop, but distinct so a holder (e.g. an
    /// active-passive group lease) can stop instead of holding a dead subscription.
    /// </summary>
    Terminal          = 3
}
