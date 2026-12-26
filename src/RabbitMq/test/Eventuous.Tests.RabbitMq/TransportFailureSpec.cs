using System.Collections.Concurrent;
using Eventuous.Producers;
using Eventuous.RabbitMq.Producers;
using Eventuous.RabbitMq.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using Eventuous.TestHelpers.TUnit.Logging;
using Eventuous.Tests.Subscriptions.Base;
using RabbitMQ.Client.Exceptions;

namespace Eventuous.Tests.RabbitMq;

/// <summary>
/// When the broker takes the consumer, the channel or the connection away, the run must end so the supervisor
/// reports the drop and resubscribes. Unreported, the subscription looks healthy and consumes nothing.
/// </summary>
[ClassDataSource<RabbitMqFixture>]
public class TransportFailureSpec(RabbitMqFixture fixture) {
    static TransportFailureSpec() => TypeMap.Instance.RegisterKnownEventTypes(typeof(TestEvent).Assembly);

    static readonly TimeSpan Deadline = TimeSpan.FromSeconds(30);

    readonly StreamName                  _exchange      = new(Guid.NewGuid().ToString());
    readonly string                      _queue         = Guid.NewGuid().ToString();
    readonly ILoggerFactory              _loggerFactory = LoggingExtensions.GetLoggerFactory();
    readonly RecordingHandler            _handler       = new();
    readonly ConcurrentQueue<Drop>       _drops         = [];

#pragma warning disable TUnit0023
    RabbitMqSubscription? _subscription;
#pragma warning restore TUnit0023
    int _subscribed;

    [Test]
    public async Task Resubscribes_when_the_broker_cancels_the_consumer(CancellationToken cancellationToken) {
        await Subscribe();

        await using (var connection = await fixture.ConnectionFactory.CreateConnectionAsync(cancellationToken))
        await using (var channel = await connection.CreateChannelAsync(cancellationToken: cancellationToken)) {
            await channel.QueueDeleteAsync(_queue, cancellationToken: cancellationToken);
        }

        await AssertRecovered(cancellationToken);
        await Assert.That(_drops.Single().Exception).IsTypeOf<InvalidOperationException>();
    }

    /// <summary>
    /// With automatic recovery on, the client restores the connection, the channel and the consumer by itself
    /// unless teardown stops it, which would leave a second consumer on the queue.
    /// </summary>
    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Resubscribes_when_the_connection_is_closed(bool automaticRecovery, CancellationToken cancellationToken) {
        await Subscribe(automaticRecovery);

        await fixture.CloseAllConnections(cancellationToken);

        await AssertRecovered(cancellationToken);
        await AssertBrokerReason(Constants.ConnectionForced);
    }

    /// <summary>
    /// The client can restore the consumer while the drop is still being reported. The run is over by then,
    /// so what that consumer receives is for the replacement to handle.
    /// </summary>
    [Test]
    public async Task Does_not_handle_messages_on_a_failed_run_after_the_client_recovers(CancellationToken cancellationToken) {
        var evt              = TestEvent.Create();
        var handledByOldRun  = -1;
        var consumerRestored = false;

        await Subscribe(whileDropping: WhileDropping);
        await fixture.CloseAllConnections(cancellationToken);

        await AssertRecovered(cancellationToken, evt);
        await Assert.That(consumerRestored).IsTrue();
        await Assert.That(handledByOldRun).IsEqualTo(0);

        return;

        async Task WhileDropping() {
            await WaitUntil(async () => await GetConsumerCount(cancellationToken) == 1, cancellationToken);
            consumerRestored = await GetConsumerCount(cancellationToken) == 1;
            await Produce(evt, cancellationToken);

            // Handling takes milliseconds once delivered, so this only has to be comfortably longer.
            await Task.Delay(500, cancellationToken);
            handledByOldRun = _handler.Handled.Count;
        }
    }

    /// <summary>
    /// Closing the channel waits for a recovery in progress, so a recovery that hangs must be stopped first.
    /// </summary>
    [Test]
    public async Task Resubscribes_when_the_client_recovery_hangs(CancellationToken cancellationToken) {
        await using var proxy = new StallingProxy(fixture.ConnectionFactory.Uri);

        await Subscribe(uri: proxy.Uri, whileDropping: () => proxy.Stalled.WaitAsync(Deadline, cancellationToken));
        await fixture.CloseAllConnections(cancellationToken);

        await AssertRecovered(cancellationToken);
        await Assert.That(proxy.Stalled.IsCompletedSuccessfully).IsTrue();

        // Before the proxy goes, so the subscription still has a broker to say goodbye to.
        await _subscription!.DisposeAsync();
    }

    [Test]
    public async Task Resubscribes_when_the_broker_closes_the_channel(CancellationToken cancellationToken) {
        // Acknowledging a delivery the channel never had is a protocol error, which the broker answers by
        // closing the channel and leaving the connection open.
        await Subscribe(failureHandler: (channel, _, _) => channel.BasicAckAsync(ulong.MaxValue, false));
        _handler.FailNext();

        var failed = TestEvent.Create();
        await Produce(failed, cancellationToken);

        await AssertRecovered(cancellationToken, failed);
        await AssertBrokerReason(Constants.PreconditionFailed);
    }

    [Test]
    public async Task Does_not_report_a_drop_when_stopped(CancellationToken cancellationToken) {
        await Subscribe();

        var unsubscribed = false;
        await _subscription!.Unsubscribe(_ => unsubscribed = true, cancellationToken);

        await Assert.That(unsubscribed).IsTrue();
        await Assert.That(_drops).IsEmpty();
        await Assert.That(_subscribed).IsEqualTo(1);

        await WaitUntil(async () => await fixture.CountConnections(_queue, cancellationToken) == 0, cancellationToken);
        await Assert.That(await fixture.CountConnections(_queue, cancellationToken)).IsEqualTo(0);
    }

    async Task AssertBrokerReason(ushort replyCode) {
        var exception = _drops.Single().Exception as OperationInterruptedException;
        await Assert.That(exception?.ShutdownReason?.ReplyCode).IsEqualTo(replyCode);
    }

    async Task AssertRecovered(CancellationToken cancellationToken, params TestEvent[] redelivered) {
        await WaitUntil(() => Task.FromResult(Volatile.Read(ref _subscribed) >= 2), cancellationToken);

        await Assert.That(_drops.Select(x => x.Reason)).IsEquivalentTo([DropReason.ServerError]);
        await Assert.That(Volatile.Read(ref _subscribed)).IsEqualTo(2);

        // The retry delay is many recovery intervals long, so what the client restored is here by now.
        await Assert.That(await fixture.CountConnections(_queue, cancellationToken)).IsEqualTo(1);
        await Assert.That(await GetConsumerCount(cancellationToken)).IsEqualTo(1u);

        var next = TestEvent.Create();
        await Produce(next, cancellationToken);

        TestEvent[] expected = [..redelivered, next];
        await WaitUntil(() => Task.FromResult(_handler.Handled.Count >= expected.Length), cancellationToken);
        await Assert.That(_handler.Handled).IsEquivalentTo(expected);
    }

    /// <summary>
    /// Returns on the deadline rather than throwing: the assertions that follow say more about what went wrong.
    /// </summary>
    static async Task WaitUntil(Func<Task<bool>> condition, CancellationToken cancellationToken) {
        var started = TimeProvider.System.GetTimestamp();

        while (!await condition() && TimeProvider.System.GetElapsedTime(started) < Deadline) {
            await Task.Delay(50, cancellationToken);
        }
    }

    async Task<uint> GetConsumerCount(CancellationToken cancellationToken) {
        await using var connection = await fixture.ConnectionFactory.CreateConnectionAsync(cancellationToken);
        await using var channel    = await connection.CreateChannelAsync(cancellationToken: cancellationToken);

        return await channel.ConsumerCountAsync(_queue, cancellationToken);
    }

    // A producer per call, so closing all connections never takes one down along with the subscription.
    async Task Produce(TestEvent evt, CancellationToken cancellationToken) {
        var producer = new RabbitMqProducer(fixture.ConnectionFactory);
        await producer.StartAsync(cancellationToken);
        await producer.Produce(_exchange, evt, new(), cancellationToken: cancellationToken);
        await producer.StopAsync(cancellationToken);
    }

    /// <param name="whileDropping">
    /// Runs inside the drop callback, which holds the supervisor back from tearing the failed run down.
    /// </param>
    async Task Subscribe(
            bool                                               automaticRecovery = true,
            RabbitMqSubscription.HandleEventProcessingFailure? failureHandler    = null,
            Uri?                                               uri               = null,
            Func<Task>?                                        whileDropping     = null
        ) {
        _subscription = new(
            new ConnectionFactory {
                Uri                      = uri ?? fixture.ConnectionFactory.Uri,
                ClientProvidedName       = _queue,
                AutomaticRecoveryEnabled = automaticRecovery,
                NetworkRecoveryInterval  = TimeSpan.FromMilliseconds(100),
                ContinuationTimeout      = TimeSpan.FromMinutes(5)
            },
            new RabbitMqSubscriptionOptions {
                SubscriptionId = _queue,
                Exchange       = _exchange,
                RetryDelay     = TimeSpan.FromSeconds(2),
                FailureHandler = failureHandler
            },
            new ConsumePipe().AddDefaultConsumer(_handler),
            _loggerFactory
        );

        await _subscription.Subscribe(
            _ => Interlocked.Increment(ref _subscribed),
            (_, reason, exception) => {
                _drops.Enqueue(new(reason, exception));
                whileDropping?.Invoke().GetAwaiter().GetResult();
            },
            CancellationToken.None
        );
    }

    [After(Test)]
    public async ValueTask DisposeAsync() {
        if (_subscription is not null) await _subscription.DisposeAsync();
    }

    sealed record Drop(DropReason Reason, Exception? Exception);

    sealed class RecordingHandler : BaseEventHandler {
        readonly ConcurrentQueue<TestEvent> _handled = [];

        int _failNext;

        public IReadOnlyCollection<TestEvent> Handled => [.. _handled];

        public void FailNext() => Volatile.Write(ref _failNext, 1);

        public override ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) {
            if (Interlocked.Exchange(ref _failNext, 0) == 1) throw new InvalidOperationException("Simulated handler failure");

            _handled.Enqueue((TestEvent)context.Message!);

            return new(EventHandlingStatus.Success);
        }
    }
}
