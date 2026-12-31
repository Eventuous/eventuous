using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Consumers;
using Eventuous.Subscriptions.Filters;
using Eventuous.Subscriptions.Registrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Shouldly;

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// The single-active group hosted service resolves group subscriptions on its background loop, outside the
/// DI singleton lock, while the metrics path resolves the same builder through the container. Both callers
/// must receive the same completed instance instead of racing the consume pipe's filter registration.
/// </summary>
public class SubscriptionResolutionConcurrencyTests {
    [Test]
    public async Task Concurrent_resolve_returns_the_same_instance(CancellationToken cancellationToken) {
        var barrier = new Barrier(2);

        await using var provider = new ServiceCollection()
            .AddSubscription<RaceSub, RaceOptions>(
                "race-sub",
                builder => builder.UseConsumer(
                    (_, handlers) => {
                        // Both callers are past the cached-instance check only once both arrive here, so the
                        // loser reaches Pipe.AddFilterLast after the winner already registered ConsumerFilter.
                        barrier.SignalAndWait(TimeSpan.FromSeconds(10), cancellationToken);

                        return new DefaultConsumer(handlers);
                    }
                )
            )
            .BuildServiceProvider();

        var builder = provider.GetSubscriptionBuilder<RaceSub, RaceOptions>("race-sub");

        var first  = Task.Run(() => builder.ResolveSubscription(provider), cancellationToken);
        var second = Task.Run(() => builder.ResolveSubscription(provider), cancellationToken);

        var both = await Task.WhenAll(first, second);

        both[0].ShouldBeSameAs(both[1]);
    }

    record RaceOptions : SubscriptionOptions;

    class RaceSub(RaceOptions options, ConsumePipe consumePipe)
        : EventSubscription<RaceOptions>(options, consumePipe, NullLoggerFactory.Instance, null) {
        protected override ValueTask Connect(SubscriptionRun run) => default;
    }
}
