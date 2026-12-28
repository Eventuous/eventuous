using DotNet.Testcontainers.Containers;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.Filters;
using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ILogger = Microsoft.Extensions.Logging.ILogger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace Eventuous.Tests.Subscriptions.Base;

public abstract class SubscriptionFixtureBase<TContainer, TSubscription, TSubscriptionOptions, TCheckpointStore, TEventHandler> : StoreFixtureBase<TContainer>
    where TEventHandler : class, IEventHandler
    where TContainer : DockerContainer
    where TCheckpointStore : class, ICheckpointStore
    where TSubscription : EventSubscription<TSubscriptionOptions>
    where TSubscriptionOptions : SubscriptionOptions {
    readonly bool     _autoStart;

    protected SubscriptionFixtureBase(bool autoStart = true, LogLevel logLevel = LogLevel.Information) : base(logLevel) {
        _autoStart = autoStart;
        TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
    }

    protected internal TEventHandler    Handler         { get; private set; } = null!;
    protected          ILogger          Log             { get; set; }         = null!;
    protected internal ICheckpointStore CheckpointStore { get; private set; } = null!;
    IMessageSubscription                Subscription    { get; set; }         = null!;
    protected internal ILoggerFactory   LoggerFactory   { get; set; }         = null!;

    /// <summary>
    /// Health check fed by the subscription's subscribed/dropped callbacks. Lets tests assert that a dropped
    /// subscription reports unhealthy and that it recovers to healthy after resubscription.
    /// </summary>
    protected internal SubscriptionHealthCheck Health { get; } = new();

    /// <summary>
    /// True between a drop and the next resubscription, tracked from the callbacks below rather than asked
    /// of the subscription.
    /// </summary>
    public bool IsDropped => _dropped;

    volatile bool _dropped;

    /// <summary>
    /// How many times the subscription dropped. Unlike <see cref="IsDropped"/>, it also shows drops that it recovered from.
    /// </summary>
    public int DropCount => Volatile.Read(ref _dropCount);

    int _dropCount;

    /// <summary>
    /// Returns the subscription's end-of-stream measure delegate (requires an <see cref="IMeasuredSubscription"/>).
    /// </summary>
    protected internal GetSubscriptionEndOfStream GetMeasure() => ((IMeasuredSubscription)Subscription).GetMeasure();

    public string SubscriptionId { get; } = $"test-{Guid.NewGuid():N}";

    protected internal ValueTask StartSubscription()
        => Subscription.Subscribe(
            id => {
                _dropped = false;
                Health.ReportHealthy(id);
                Log.LogInformation("{Subscription} subscribed", id);
            },
            (id, reason, ex) => {
                _dropped = true;
                Interlocked.Increment(ref _dropCount);
                Health.ReportUnhealthy(id, ex);
                Log.LogWarning(ex, "{Subscription} dropped {Reason}", id, reason);
            },
            CancellationToken.None
        );

    protected internal ValueTask StopSubscription() => Subscription.UnsubscribeWithLog(Log);

    /// <summary>
    /// Replaces the stopped subscription with a new instance that shares nothing with it except the stores and
    /// the handler, like a process restart does.
    /// </summary>
    protected internal async Task ReplaceSubscription() {
        await ((IAsyncDisposable)Subscription).DisposeAsync();
        var options = Provider.GetRequiredService<IOptionsMonitor<TSubscriptionOptions>>().Get(SubscriptionId);
        Subscription = ActivatorUtilities.CreateInstance<TSubscription>(Provider, options, new ConsumePipe().AddDefaultConsumer(Handler));
    }

    protected abstract TCheckpointStore GetCheckpointStore(IServiceProvider sp);

    protected abstract void ConfigureSubscription(TSubscriptionOptions options);

    protected override void SetupServices(IServiceCollection services) {
        services.AddCheckpointStore(GetCheckpointStore);

        services.AddSubscription<TSubscription, TSubscriptionOptions>(
            SubscriptionId,
            b => {
                b.AddEventHandler<TEventHandler>();
                b.Configure(ConfigureSubscription);
            }
        );

        services.AddSingleton<IMessageSubscription>(sp => sp.GetSubscriptionBuilder<TSubscription, TSubscriptionOptions>(SubscriptionId).ResolveSubscription(sp));

        var host = services.First(x => !x.IsKeyedService && x.ImplementationFactory?.GetType() == typeof(Func<IServiceProvider, SubscriptionHostedService>));
        services.Remove(host);
    }

    protected override void GetDependencies(IServiceProvider provider) {
        provider.AddEventuousLogs();
        base.GetDependencies(provider);
        CheckpointStore = provider.GetRequiredService<ICheckpointStore>();
        Subscription    = provider.GetRequiredService<IMessageSubscription>();
        Handler         = provider.GetRequiredKeyedService<TEventHandler>(SubscriptionId);
        LoggerFactory   = provider.GetRequiredService<ILoggerFactory>();
        Log             = LoggerFactory.CreateLogger(GetType());
    }

    public abstract Task<ulong> GetLastPosition();

    public override async Task InitializeAsync() {
        await base.InitializeAsync();
        if (_autoStart) await StartSubscription();
    }

    public override async ValueTask DisposeAsync() {
        // Guarded so an initialisation failure before GetDependencies (e.g. a container never ready) still
        // reaches the base's teardown, which releases it.
        try {
            if (_autoStart) await StopSubscription();
        } catch (Exception) {
            // Must not cost us the container the base holds.
        } finally {
            try {
                // The provider only owns the original subscription, not the one made by ReplaceSubscription.
                if (Subscription is IAsyncDisposable subscription) await subscription.DisposeAsync();
            } catch (Exception) {
                // Same as above.
            } finally {
                await base.DisposeAsync();
            }
        }
    }
}
