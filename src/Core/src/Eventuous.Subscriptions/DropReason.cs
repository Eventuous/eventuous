namespace Eventuous.Subscriptions;

public enum DropReason {
    ServerError       = 1,
    SubscriptionError = 2,

    /// <summary>
    /// The subscription itself terminated — the supervisor loop is gone and will not retry. Reported
    /// through <see cref="OnDropped"/> for health and logging; holders detect the stop by polling
    /// <see cref="IMessageSubscription.IsRunning"/> instead.
    /// </summary>
    Terminal          = 3
}
