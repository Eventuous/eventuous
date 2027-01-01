using System.Collections.Concurrent;
using Eventuous.Producers;
using Eventuous.RabbitMq.Producers;
using Eventuous.RabbitMq.Subscriptions;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using Eventuous.TestHelpers.TUnit.Logging;
using Eventuous.Tests.Subscriptions;
using Eventuous.Tests.Subscriptions.Base;
using RabbitMQ.Client.Exceptions;
using TUnit.Assertions.Enums;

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
    int _recoveries;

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
    /// The client starts recovering on its own schedule, so stopping it can't wait for teardown: a recovery
    /// under way by then would consume on a run that is over, and closing the channel would wait for it.
    /// </summary>
    [Test]
    public async Task Does_not_let_the_client_recover_while_the_drop_is_reported(CancellationToken cancellationToken) {
        var connections = -1;

        await Subscribe(whileDropping: WhileDropping);
        await fixture.CloseAllConnections(cancellationToken);

        await AssertRecovered(cancellationToken);
        await Assert.That(connections).IsEqualTo(0);

        // Also rules out a recovery that came and went before the count above.
        await Assert.That(Volatile.Read(ref _recoveries)).IsEqualTo(0);

        return;

        async Task WhileDropping() {
            // Ten recovery intervals.
            await Task.Delay(TimeSpan.FromSeconds(1), cancellationToken);
            connections = await fixture.CountConnections(_queue, cancellationToken);
        }
    }

    /// <summary>
    /// Deliveries the client had buffered when the connection went away still reach the subscription, and the
    /// broker sends them again to the replacement.
    /// </summary>
    [Test]
    public async Task Leaves_buffered_deliveries_to_the_replacement(CancellationToken cancellationToken) {
        var serializer = new BlockingSerializer();

        await Subscribe(
            whileDropping: () => {
                serializer.Release();

                return Task.CompletedTask;
            },
            serializer: serializer
        );

        // Both fit in the prefetch, and the client reads them before it reads the close that follows.
        TestEvent[] events = [TestEvent.Create(), TestEvent.Create()];
        foreach (var evt in events) await Produce(evt, cancellationToken);
        await WaitUntil(async () => await GetReadyCount(cancellationToken) == 0, cancellationToken);
        await Assert.That(await GetReadyCount(cancellationToken)).IsEqualTo(0u);
        await serializer.Entered.WaitAsync(Deadline, cancellationToken);

        await fixture.CloseAllConnections(cancellationToken);

        await WaitUntil(() => Task.FromResult(Volatile.Read(ref _subscribed) >= 2), cancellationToken);
        await WaitUntil(() => Task.FromResult(_handler.Handled.Contains(events[1])), cancellationToken);
        await Assert.That(Volatile.Read(ref _subscribed)).IsEqualTo(2);

        // Teardown waits for the client to hand over everything it had buffered, so the failed run is done by now.
        await Assert.That(serializer.Deserialized.Count(x => x.Equals(events[0]))).IsEqualTo(2);
        await Assert.That(serializer.Deserialized.Count(x => x.Equals(events[1]))).IsEqualTo(1);
        await Assert.That(_handler.Handled.Count(x => x == events[1])).IsEqualTo(1);
    }

    [Test]
    public async Task Does_not_handle_buffered_deliveries_after_one_fails(CancellationToken cancellationToken) {
        var serializer = new BlockingSerializer();
        serializer.Release();

        var fail                = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var logs                = new CapturingLoggerFactory(LogLevel.Debug);
        var workerIsDone        = false;
        var handledWhileDropped = -1;
        _handler.FailNext(fail.Task);

        await Subscribe(
            whileDropping: async () => {
                // The run's token isn't cancelled until this returns
                await WaitUntil(() => Task.FromResult(WorkerIsDone()), cancellationToken);
                Volatile.Write(ref workerIsDone, WorkerIsDone());
                Volatile.Write(ref handledWhileDropped, _handler.Handled.Count);
            },
            serializer: serializer,
            throwOnError: true,
            loggerFactory: logs
        );

        TestEvent[] events = [TestEvent.Create(), TestEvent.Create()];

        try {
            foreach (var evt in events) await Produce(evt, cancellationToken);

            // The second delivery is waiting for the handler to finish with the first one
            await WaitUntil(() => Task.FromResult(serializer.Deserialized.Count == 2), cancellationToken);
            await Assert.That(serializer.Deserialized.Cast<TestEvent>()).IsEquivalentTo(events, CollectionOrdering.Matching);
        } finally {
            fail.SetResult();
        }

        await WaitUntil(() => Task.FromResult(events.All(_handler.Handled.Contains) && Volatile.Read(ref handledWhileDropped) >= 0), cancellationToken);
        await Assert.That(Volatile.Read(ref workerIsDone)).IsTrue();
        await Assert.That(Volatile.Read(ref handledWhileDropped)).IsEqualTo(0);
        await Assert.That(_handler.Handled).IsEquivalentTo(events, CollectionOrdering.Matching);

        return;

        // The second delivery is either handled or left for the next run
        bool WorkerIsDone() => _handler.Handled.Count > 0 || logs.Count("its run is over") > 0;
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

    async Task<uint> GetReadyCount(CancellationToken cancellationToken) {
        await using var connection = await fixture.ConnectionFactory.CreateConnectionAsync(cancellationToken);
        await using var channel    = await connection.CreateChannelAsync(cancellationToken: cancellationToken);

        return await channel.MessageCountAsync(_queue, cancellationToken);
    }

    // A producer per call, so closing all connections never takes one down along with the subscription.
    async Task Produce(TestEvent evt, CancellationToken cancellationToken) {
        var producer = new RabbitMqProducer(fixture.ConnectionFactory);
        await producer.StartAsync(cancellationToken);
        await producer.Produce(_exchange, evt, new(), cancellationToken: cancellationToken);
        await producer.StopAsync(cancellationToken);
    }

    /// <param name="automaticRecovery">Whether the client recovers lost connections by itself.</param>
    /// <param name="failureHandler">Custom handler for event processing failures.</param>
    /// <param name="whileDropping">
    /// Runs inside the drop callback, which holds the supervisor back from tearing the failed run down.
    /// </param>
    /// <param name="serializer">Custom event serializer.</param>
    /// <param name="throwOnError">Whether a handler failure ends the run.</param>
    /// <param name="loggerFactory">Custom logger factory.</param>
    async Task Subscribe(
            bool                                               automaticRecovery = true,
            RabbitMqSubscription.HandleEventProcessingFailure? failureHandler    = null,
            Func<Task>?                                        whileDropping     = null,
            IEventSerializer?                                  serializer        = null,
            bool                                               throwOnError      = false,
            ILoggerFactory?                                    loggerFactory     = null
        ) {
        _subscription = new(
            new ConnectionFactory {
                Uri                      = fixture.ConnectionFactory.Uri,
                ClientProvidedName       = _queue,
                AutomaticRecoveryEnabled = automaticRecovery,
                NetworkRecoveryInterval  = TimeSpan.FromMilliseconds(100),
                TopologyRecoveryFilter   = new() {
                    ExchangeFilter = _ => {
                        Interlocked.Increment(ref _recoveries);

                        return true;
                    }
                }
            },
            new RabbitMqSubscriptionOptions {
                SubscriptionId = _queue,
                Exchange       = _exchange,
                RetryDelay     = TimeSpan.FromSeconds(2),
                FailureHandler = failureHandler,
                ThrowOnError   = throwOnError
            },
            new ConsumePipe().AddDefaultConsumer(_handler),
            loggerFactory ?? _loggerFactory,
            serializer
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

    /// <summary>
    /// Holds the client's dispatcher on the first delivery, so the ones behind it stay buffered.
    /// </summary>
    sealed class BlockingSerializer : IEventSerializer {
        readonly TaskCompletionSource _entered  = new(TaskCreationOptions.RunContinuationsAsynchronously);
        readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);

        readonly ConcurrentQueue<object> _deserialized = [];

        public Task Entered => _entered.Task;

        public IReadOnlyCollection<object> Deserialized => [.. _deserialized];

        public void Release() => _released.TrySetResult();

        public DeserializationResult DeserializeEvent(ReadOnlySpan<byte> data, string eventType, string contentType) {
            _entered.TrySetResult();
            _released.Task.Wait(Deadline);

            var result = EventSerializer.Default.DeserializeEvent(data, eventType, contentType);
            if (result is DeserializationResult.SuccessfullyDeserialized success) _deserialized.Enqueue(success.Payload);

            return result;
        }

        public SerializationResult SerializeEvent(object evt) => EventSerializer.Default.SerializeEvent(evt);
    }

    sealed record Drop(DropReason Reason, Exception? Exception);

    sealed class RecordingHandler : BaseEventHandler {
        readonly ConcurrentQueue<TestEvent> _handled = [];

        Task? _failAfter;

        int _failNext;

        public IReadOnlyCollection<TestEvent> Handled => [.. _handled];

        /// <param name="after">The handler fails when this task is completed.</param>
        public void FailNext(Task? after = null) {
            _failAfter = after;
            Volatile.Write(ref _failNext, 1);
        }

        public override async ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) {
            if (Interlocked.Exchange(ref _failNext, 0) == 1) {
                if (_failAfter is not null) await _failAfter;

                throw new InvalidOperationException("Simulated handler failure");
            }

            _handled.Enqueue((TestEvent)context.Message!);

            return EventHandlingStatus.Success;
        }
    }
}
