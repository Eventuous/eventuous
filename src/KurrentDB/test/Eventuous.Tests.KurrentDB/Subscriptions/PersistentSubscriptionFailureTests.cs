using System.Collections.Concurrent;
using Eventuous.KurrentDB.Subscriptions;
using Eventuous.Producers;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using Eventuous.Tests.KurrentDB.Subscriptions.Fixtures;
using Eventuous.Tests.Subscriptions.Base;
using KurrentDB.Client;

namespace Eventuous.Tests.KurrentDB.Subscriptions;

public class PersistentSubscriptionFailureTests {
    [Test]
    [Category("Persistent subscription")]
    public async Task Esdb_ShouldParkMessageWhenHandlerFails(CancellationToken cancellationToken) {
        var fixture = new PersistentSubscriptionFixture<StreamPersistentSubscription, StreamPersistentSubscriptionOptions, AlwaysFailingHandler>(
            new(),
            CreateSubscription,
            autoStart: false
        );

        await fixture.InitializeAsync();
        var started = false;

        try {
            await fixture.Start();
            started = true;

            var testEvent = TestEvent.Create();
            await fixture.Producer.Produce(fixture.Stream, testEvent, new(), cancellationToken: cancellationToken);

            var parkedStream = $"$persistentsubscription-{fixture.Stream}::{fixture.SubscriptionId}-parked";
            var parked       = await ReadFirstParkedEvent(fixture.Client, parkedStream, TimeSpan.FromSeconds(20), cancellationToken)
                            ?? throw new TimeoutException($"No event was parked on {parkedStream} within the timeout");

            await Assert.That(parked.Event.EventStreamId).IsEqualTo(fixture.Stream.ToString());
            await Assert.That(parked.Event.EventType).IsEqualTo(TestEvent.TypeName);
            await Assert.That(fixture.Handler.Failures).IsGreaterThan(0);
        } finally {
            // Fixture only auto-stops when autoStart is true, so stop explicitly to avoid leaking the subscription.
            if (started) await fixture.Stop();
            await fixture.DisposeAsync();
        }
    }

    [Test]
    [Category("Persistent subscription")]
    public async Task ShouldParkMessageThatCannotBeDeserialized(CancellationToken cancellationToken) {
        var fixture = new PersistentSubscriptionFixture<StreamPersistentSubscription, StreamPersistentSubscriptionOptions, AlwaysFailingHandler>(
            new(),
            CreateSubscription,
            autoStart: false
        );

        await fixture.InitializeAsync();
        var started = false;

        try {
            await fixture.Start();
            started = true;

            var malformed = new EventData(Uuid.NewUuid(), TestEvent.TypeName, "not a JSON document"u8.ToArray());
            await fixture.Client.AppendToStreamAsync(fixture.Stream, StreamState.Any, [malformed], cancellationToken: cancellationToken);

            var parkedStream = $"$persistentsubscription-{fixture.Stream}::{fixture.SubscriptionId}-parked";
            var parked       = await ReadFirstParkedEvent(fixture.Client, parkedStream, TimeSpan.FromSeconds(20), cancellationToken)
                            ?? throw new TimeoutException($"No event was parked on {parkedStream} within the timeout");

            await Assert.That(parked.Event.EventId).IsEqualTo(malformed.EventId);
            await Assert.That(fixture.Handler.Failures).IsEqualTo(0);
        } finally {
            if (started) await fixture.Stop();
            await fixture.DisposeAsync();
        }
    }

    /// <summary>
    /// Stopping closes the connection, so the event can't be acknowledged or rejected, and the server delivers it again.
    /// It isn't a processing failure, whatever the handler made of the cancellation.
    /// </summary>
    [Test]
    [Category("Persistent subscription")]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldRedeliverWithoutReportingFailureWhenStoppedWhileHandling(bool handlerThrows, CancellationToken cancellationToken) {
        var reportedFailures = new ConcurrentQueue<Exception>();

        var fixture = new PersistentSubscriptionFixture<StreamPersistentSubscription, StreamPersistentSubscriptionOptions, StoppedWhileHandlingHandler>(
            new(handlerThrows),
            (id, connectionString, stream, handler, loggerFactory) => new(
                new KurrentDBClient(KurrentDBClientSettings.Create(connectionString)),
                new() {
                    StreamName     = stream,
                    SubscriptionId = id,
                    ThrowOnError   = true,
                    FailureHandler = (_, _, _, exception) => {
                        reportedFailures.Enqueue(exception);

                        return Task.CompletedTask;
                    },
                    // The timeout is longer than the test, so only the closed connection can cause the redelivery
                    SubscriptionSettings = new(resolveLinkTos: false, messageTimeout: TimeSpan.FromMinutes(2)),
                },
                new ConsumePipe().AddDefaultConsumer(handler),
                loggerFactory
            ),
            autoStart: false
        );

        await fixture.InitializeAsync();
        var started = false;

        try {
            await fixture.Start();
            started = true;

            await fixture.Producer.Produce(fixture.Stream, TestEvent.Create(), new(), cancellationToken: cancellationToken);
            await fixture.Handler.Entered.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);

            await fixture.Stop();
            started = false;

            await fixture.Start();
            started = true;

            await fixture.Handler.Redelivered.WaitAsync(TimeSpan.FromSeconds(20), cancellationToken);

            await Assert.That(reportedFailures).IsEmpty();
        } finally {
            if (started) await fixture.Stop();
            await fixture.DisposeAsync();
        }
    }

    static StreamPersistentSubscription CreateSubscription(string id, string connectionString, StreamName stream, AlwaysFailingHandler handler, ILoggerFactory loggerFactory) {
        var settings = KurrentDBClientSettings.Create(connectionString);

        return new(
            new KurrentDBClient(settings),
            new() {
                StreamName     = stream,
                SubscriptionId = id,
                ThrowOnError   = true,
                SubscriptionSettings = new(
                    resolveLinkTos: false,
                    messageTimeout: TimeSpan.FromSeconds(2),
                    maxRetryCount: 0
                )
            },
            new ConsumePipe().AddDefaultConsumer(handler),
            loggerFactory
        );
    }

    static async Task<ResolvedEvent?> ReadFirstParkedEvent(KurrentDBClient client, string parkedStream, TimeSpan timeout, CancellationToken cancellationToken) {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        cts.CancelAfter(timeout);

        while (!cts.Token.IsCancellationRequested) {
            try {
                var read  = client.ReadStreamAsync(
                    Direction.Forwards,
                    parkedStream,
                    StreamPosition.Start,
                    maxCount: 1,
                    resolveLinkTos: true,
                    cancellationToken: cts.Token
                );
                var state = await read.ReadState;

                if (state == ReadState.Ok) {
                    await foreach (var resolved in read) {
                        return resolved;
                    }
                }
            } catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) {
                return null;
            }

            try {
                await Task.Delay(200, cts.Token);
            } catch (OperationCanceledException) when (cts.Token.IsCancellationRequested) {
                return null;
            }
        }

        return null;
    }
}

public class AlwaysFailingHandler : BaseEventHandler {
    int _failures;

    public int Failures => Volatile.Read(ref _failures);

    public override ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) {
        Interlocked.Increment(ref _failures);

        throw new InvalidOperationException("Simulated handler failure");
    }
}

/// <summary>Holds the first delivery until the subscription stops, and handles the next one.</summary>
public class StoppedWhileHandlingHandler(bool throwWhenStopped) : BaseEventHandler {
    readonly TaskCompletionSource _entered     = new(TaskCreationOptions.RunContinuationsAsynchronously);
    readonly TaskCompletionSource _redelivered = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Entered     => _entered.Task;
    public Task Redelivered => _redelivered.Task;

    public override async ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) {
        if (!_entered.TrySetResult()) {
            _redelivered.TrySetResult();

            return EventHandlingStatus.Success;
        }

        try {
            await Task.Delay(Timeout.Infinite, context.CancellationToken);
        } catch (OperationCanceledException) when (!throwWhenStopped) {
            // This handler completes normally when it's cancelled
        }

        return EventHandlingStatus.Success;
    }
}
