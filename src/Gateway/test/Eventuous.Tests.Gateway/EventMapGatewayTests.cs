using System.Collections.Concurrent;
using Eventuous.Gateway;
using Eventuous.Producers;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using Eventuous.Subscriptions.Registrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// The types are internal, as the generated context converters need access to them
// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable NotAccessedPositionalProperty.Global
// ReSharper disable ClassNeverInstantiated.Local

namespace Eventuous.Tests.Gateway;

/// <summary>
/// A gateway that doesn't wait for the producer settles the original message later, although it gets the converted one.
/// </summary>
public class EventMapGatewayTests {
    const string SubscriptionId = "mapped-gateway";

    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    [Test]
    public async Task MappedMessageIsNotAcknowledgedEarly(CancellationToken cancellationToken) {
        await using var gateway = await Gateway.Start(cancellationToken);

        // Messages are handled one by one, so the first one is done when the second one is produced
        await gateway.Producer.WaitForMessages(2, cancellationToken);

        await Assert.That(await gateway.StopAndGetCheckpoint(cancellationToken)).IsNull();
    }

    [Test]
    public async Task ProducerAckAcknowledgesOriginalContext(CancellationToken cancellationToken) {
        await using var gateway = await Gateway.Start(cancellationToken);

        var messages = await gateway.Producer.WaitForMessages(2, cancellationToken);
        await messages[0].Ack<HoldingProducer>();

        await Assert.That(await gateway.StopAndGetCheckpoint(cancellationToken)).IsEqualTo(0UL);
    }

    [Test]
    public async Task ProducerNackFailsOriginalContext(CancellationToken cancellationToken) {
        await using var gateway = await Gateway.Start(cancellationToken);

        var messages = await gateway.Producer.WaitForMessages(2, cancellationToken);
        var failure  = new InvalidOperationException("broker is down");
        await messages[0].Nack<HoldingProducer>("failed", failure);

        await Assert.That(await gateway.Dropped.WaitAsync(Timeout, cancellationToken)).IsSameReferenceAs(failure);
        await Assert.That(await gateway.StopAndGetCheckpoint(cancellationToken)).IsNull();
    }

    [Test]
    public async Task OriginalMessageIsDomainEvent(CancellationToken cancellationToken) {
        await using var gateway = await Gateway.Start(cancellationToken);

        var messages = await gateway.Producer.WaitForMessages(1, cancellationToken);

        await Assert.That(messages[0].Message).IsEqualTo(new Shipped(1));
        await Assert.That(messages[0].GetOriginalMessage()).IsEqualTo(new Shipped(1));
        await Assert.That(messages[0].GetOriginalMessageType()).IsEqualTo("shipped.v1");
    }

    internal record ShippedV1(int Number);

    internal record Shipped(int Number);

    sealed class Gateway(ServiceProvider provider, NoOpCheckpointStore store, Task<Exception?> dropped) : IAsyncDisposable {
        public HoldingProducer  Producer => provider.GetRequiredService<HoldingProducer>();
        public Task<Exception?> Dropped  => dropped;

        public static async Task<Gateway> Start(CancellationToken cancellationToken) {
            var map    = EventMap.Create(x => x.Read<ShippedV1, Shipped>("shipped.v1", e => new(e.Number)));
            var mapper = new TypeMapper();
            map.RegisterTypes(mapper);

            var store   = new NoOpCheckpointStore();
            var dropped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

            var provider = new ServiceCollection()
                .AddGateway<TwoMessagesSub, TwoMessagesOptions, HoldingProducer, ProduceOptions>(
                    SubscriptionId,
                    context => new([new(new("target"), context.Message!, null, new())]),
                    options => {
                        options.ThrowOnError              = true;
                        options.RetryDelay                = TimeSpan.FromMinutes(1);
                        options.CheckpointCommitBatchSize = 1;
                    },
                    builder => builder
                        .UseSerializer(_ => new DefaultEventSerializer(new(), mapper))
                        .UseCheckpointStore(_ => store)
                        .UseEventMap(map),
                    awaitProduce: false
                )
                .BuildServiceProvider();

            var gateway = new Gateway(provider, store, dropped.Task);

            try {
                await provider.GetRequiredService<TwoMessagesSub>().Subscribe(_ => { }, (_, _, e) => dropped.TrySetResult(e), cancellationToken);
            } catch {
                await gateway.DisposeAsync();

                throw;
            }

            return gateway;
        }

        /// <summary>
        /// Stopping flushes the checkpoint, so it includes all acknowledged messages.
        /// </summary>
        public async Task<ulong?> StopAndGetCheckpoint(CancellationToken cancellationToken) {
            await provider.GetRequiredService<TwoMessagesSub>().Unsubscribe(_ => { }, cancellationToken);

            return (await store.GetLastCheckpoint(SubscriptionId, cancellationToken)).Position;
        }

        public ValueTask DisposeAsync() => provider.DisposeAsync();
    }

    record ProduceOptions;

    /// <summary>
    /// Keeps the messages, so the test decides when to call back.
    /// </summary>
    class HoldingProducer : BaseProducer<ProduceOptions> {
        readonly ConcurrentQueue<ProducedMessage> _messages = new();
        readonly SemaphoreSlim                    _produced = new(0);

        public async Task<ProducedMessage[]> WaitForMessages(int count, CancellationToken cancellationToken) {
            for (var i = 0; i < count; i++) {
                if (!await _produced.WaitAsync(Timeout, cancellationToken)) throw new TimeoutException($"Only {i} messages were produced");
            }

            return [.. _messages];
        }

        protected override Task ProduceMessages(
                StreamName                   stream,
                IEnumerable<ProducedMessage> messages,
                ProduceOptions?              options,
                CancellationToken            cancellationToken = default
            ) {
            foreach (var message in messages) {
                _messages.Enqueue(message);
                _produced.Release();
            }

            return Task.CompletedTask;
        }
    }

    record TwoMessagesOptions : SubscriptionWithCheckpointOptions;

    class TwoMessagesSub(TwoMessagesOptions options, ICheckpointStore checkpointStore, ConsumePipe consumePipe, IEventSerializer eventSerializer)
        : EventSubscriptionWithCheckpoint<TwoMessagesOptions>(
            options,
            checkpointStore,
            consumePipe,
            1,
            SubscriptionKind.All,
            NullLoggerFactory.Instance,
            eventSerializer,
            null
        ) {
        protected override async ValueTask Connect(SubscriptionRun run) {
            for (ulong i = 0; i < 2; i++) {
                var context = new MessageConsumeContext(
                    Guid.NewGuid().ToString(),
                    "shipped.v1",
                    "application/json",
                    "source",
                    i,
                    i,
                    i,
                    run.NextSequence(),
                    DateTime.UtcNow,
                    new ShippedV1((int)i + 1),
                    new(),
                    SubscriptionId,
                    run.Token
                ) { LogContext = Log };

                await HandleInternal(run, context);
            }
        }
    }
}
