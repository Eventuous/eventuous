using System.Collections.Concurrent;
using System.Diagnostics;
using System.Diagnostics.Metrics;
using Eventuous.Diagnostics;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Checkpoints;
using Eventuous.Subscriptions.Consumers;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Diagnostics;
using Eventuous.Subscriptions.Filters;
using Eventuous.Subscriptions.Registrations;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// The types are internal, as the generated context converters need access to them
// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable NotAccessedPositionalProperty.Global
// ReSharper disable AccessToDisposedClosure

namespace Eventuous.Tests.Subscriptions;

public class SubscriptionEventMapTests {
    const string SubscriptionId = "event-map";

    static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);

    static readonly EventMap Map = EventMap.Create(x => x
        .Read<V1, D>("v1", e => e.A < 0 ? throw new InvalidOperationException("negative") : new(e.A))
        .Map<D, V2>("v2", e => new(e.A), e => new(e.A))
    );

    [Test]
    public async Task HandlerGetsDomainEventForAllVersions() {
        var handler = new Recorder();

        await using var provider = Direct(builder => builder.UseEventMap(Map).AddEventHandler(handler));

        await Handle(provider, new V1(1));
        await Handle(provider, new V2(2));
        await Handle(provider, new Other(3));

        await Assert.That(handler.Handled.ToArray()).IsEquivalentTo(new object[] { new D(1), new D(2), new Other(3) });
    }

    [Test]
    public async Task UnmappedSubscriptionGetsStoredContract() {
        var mapped = new Recorder();
        var raw    = new Recorder();

        await using var first  = Direct(builder => builder.UseEventMap(Map).AddEventHandler(mapped));
        await using var second = Direct(builder => builder.AddEventHandler(raw));

        var message = new V1(1);
        await Handle(first, message);
        await Handle(second, message);

        await Assert.That(mapped.Handled.Single()).IsEqualTo(new D(1));
        await Assert.That(raw.Handled.Single()).IsSameReferenceAs(message);
    }

    [Test]
    public async Task UnmappedSubscriptionHasNoEventMapFilter() {
        await using var mapped = Direct(builder => builder.UseEventMap(Map).AddEventHandler(new Recorder()));
        await using var raw    = Direct(builder => builder.AddEventHandler(new Recorder()));

        await Assert.That(mapped.GetRequiredService<DirectSub>().Pipe.RegisteredFilters.OfType<EventMapFilter>().Count()).IsEqualTo(1);
        await Assert.That(raw.GetRequiredService<DirectSub>().Pipe.RegisteredFilters.OfType<EventMapFilter>().Count()).IsEqualTo(0);
    }

    [Test]
    public async Task OrderOfUseEventMapAndAddEventHandlerIsFree() {
        var handler = new Recorder();

        await using var provider = Direct(builder => builder.AddEventHandler(handler).UseEventMap(Map));

        await Handle(provider, new V1(1));

        await Assert.That(handler.Handled.Single()).IsEqualTo(new D(1));
    }

    [Test]
    public async Task CustomConsumerGetsDomainEvent() {
        var consumer = new RecordingConsumer();

        await using var provider = Direct(builder => builder.UseEventMap(Map).UseConsumer((_, _) => consumer));

        await Handle(provider, new V1(1));

        await Assert.That(consumer.Received).IsEqualTo(new D(1));
    }

    [Test]
    public async Task EarlierFilterAndPartitionKeyGetStoredContract() {
        var     handler      = new Recorder();
        var     filter       = new RecordingFilter();
        object? partitionKey = null;

        await using var provider = Direct(builder => builder
            .UseEventMap(Map)
            .AddEventHandler(handler)
            .WithPartitioning(
                2,
                ctx => {
                    partitionKey = ctx.Message;

                    return "key";
                }
            )
            .AddConsumeFilterFirst(filter)
        );

        await HandleAsync(provider, new V1(1));

        await Assert.That(filter.Received).IsEqualTo(new V1(1));
        await Assert.That(partitionKey).IsEqualTo(new V1(1));
        await Assert.That(handler.Handled.Single()).IsEqualTo(new D(1));
    }

    [Test]
    public async Task PayloadlessMessageIsIgnored() {
        var handler = new Recorder();

        await using var provider = Direct(builder => builder.UseEventMap(Map).AddEventHandler(handler));

        var context = await Handle(provider, null);

        await Assert.That(context.WasIgnored()).IsTrue();
        await Assert.That(handler.Handled).IsEmpty();
    }

    [Test]
    public async Task FailureWithThrowOnErrorThrows() {
        var handler = new Recorder();

        await using var provider = Direct(builder => builder.Configure(x => x.ThrowOnError = true).UseEventMap(Map).AddEventHandler(handler));

        var exception = await Assert.That(async () => await Handle(provider, new V1(-1))).Throws<SubscriptionException>();

        await Assert.That(exception!.InnerException).IsTypeOf<EventMappingException>();
        await Assert.That(handler.Handled).IsEmpty();
    }

    [Test]
    public async Task FailureWithoutThrowOnErrorIsRecorded() {
        var handler = new Recorder();

        await using var provider = Direct(builder => builder.UseEventMap(Map).AddEventHandler(handler));

        var context = await Handle(provider, new V1(-1));

        await Assert.That(context.HasFailed()).IsTrue();
        await Assert.That(context.HandlingResults.GetException()).IsTypeOf<EventMappingException>();
        await Assert.That(handler.Handled).IsEmpty();
    }

    [Test]
    [NotInParallel]
    public async Task FailureIsCountedInMetrics() {
        const string subscriptionId = "event-map-metrics";

        var handlers = new ConcurrentQueue<string>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) => {
            if (instrument.Name == SubscriptionMetrics.ErrorCountName) meterListener.EnableMeasurementEvents(instrument);
        };

        listener.SetMeasurementEventCallback<long>((_, _, tags, _) => {
                var all = tags.ToArray().ToDictionary(x => x.Key, x => x.Value as string);
                if (all[SubscriptionMetrics.SubscriptionIdTag] == subscriptionId) handlers.Enqueue(all[SubscriptionMetrics.EventHandlerTag]!);
            }
        );
        listener.Start();

        using var metrics = new SubscriptionMetrics([]);

        await using var provider = Direct(builder => builder.UseEventMap(Map).AddEventHandler(new Recorder()));

        var subscription = provider.GetRequiredService<DirectSub>();
        await subscription.Handle(Context(new V1(1), 0, subscriptionId));
        await Assert.That(handlers).IsEmpty();

        await subscription.Handle(Context(new V1(-1), 1, subscriptionId));
        await Assert.That(handlers.ToArray()).IsEquivalentTo([nameof(EventMapFilter)]);
    }

    [Test]
    public async Task CheckpointStaysBeforeFailedEvent(CancellationToken cancellationToken) {
        var handler = new Recorder();
        var store   = new NoOpCheckpointStore();
        var dropped = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var provider     = Checkpointed(true, store, handler, new V1(0), new V1(-1), new V1(2));
        var             subscription = provider.GetRequiredService<PollingSub>();

        await subscription.Subscribe(_ => { }, (_, _, e) => dropped.TrySetResult(e), cancellationToken);
        var exception = await dropped.Task.WaitAsync(Timeout, cancellationToken);
        await subscription.Unsubscribe(_ => { }, cancellationToken);

        await Assert.That(exception).IsTypeOf<EventMappingException>();
        var checkpoint = await store.GetLastCheckpoint(SubscriptionId, cancellationToken);
        await Assert.That(checkpoint.Position).IsEqualTo(0UL);
    }

    [Test]
    public async Task CheckpointPassesFailedEvent(CancellationToken cancellationToken) {
        var handler = new Recorder();
        var store   = new NoOpCheckpointStore();

        await using var provider     = Checkpointed(false, store, handler, new V1(0), new V1(-1), new V1(2));
        var             subscription = provider.GetRequiredService<PollingSub>();

        await subscription.Subscribe(_ => { }, (_, _, _) => { }, cancellationToken);
        // The event is acknowledged after the handler is done, so only the checkpoint tells when it's safe to stop
        await Assert.That(await Wait.Until(async () => (await store.GetLastCheckpoint(SubscriptionId, cancellationToken)).Position == 2, Timeout)).IsTrue();
        await subscription.Unsubscribe(_ => { }, cancellationToken);

        await Assert.That(handler.Handled.ToArray()).IsEquivalentTo(new object[] { new D(0), new D(2) });
    }

    /// <summary>
    /// The filters before the partitions get the control back while the event is still being converted, or after it failed.
    /// They must not acknowledge it in either case.
    /// </summary>
    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task CheckpointStaysBeforeFailedEventInPartition(bool returnAfterFailure, CancellationToken cancellationToken) {
        using var fail = new ManualResetEventSlim(returnAfterFailure);

        var converting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var returned   = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dropped    = new TaskCompletionSource<Exception?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler    = new Recorder();
        var store      = new NoOpCheckpointStore();

        var map = EventMap.Create(x => x.Read<V1, D>("v1", e => {
                    if (e.A >= 0) return new(e.A);

                    converting.TrySetResult();
                    fail.Wait(Timeout);

                    throw new InvalidOperationException("negative");
                }
            )
        );

        await using var provider = Checkpointed(
            true,
            store,
            handler,
            map,
            builder => builder
                .AddEventHandler(new SecondHandler())
                .AddConsumeFilterFirst(new PartitioningFilter(2, ctx => ctx.GlobalPosition.ToString(), uint.Parse))
                .AddConsumeFilterFirst(new ReturnControl(ReturnFromPartition)),
            new V1(-1),
            new V1(1)
        );
        var subscription = provider.GetRequiredService<PollingSub>();

        await subscription.Subscribe(_ => { }, (_, _, e) => dropped.TrySetResult(e), cancellationToken);

        if (!returnAfterFailure) {
            // The second event only gets here when the filters before the partitions are done with the first one
            await Assert.That(await Wait.Until(() => handler.Handled.Contains(new D(1)), Timeout)).IsTrue();
            fail.Set();
        }

        await Assert.That(await returned.Task.WaitAsync(Timeout * 2, cancellationToken)).IsTrue();
        var exception = await dropped.Task.WaitAsync(Timeout, cancellationToken);
        await subscription.Unsubscribe(_ => { }, cancellationToken);

        await Assert.That(exception).IsTypeOf<EventMappingException>();
        var checkpoint = await store.GetLastCheckpoint(SubscriptionId, cancellationToken);
        await Assert.That(checkpoint.Position).IsNull();

        return;

        async Task ReturnFromPartition(IMessageConsumeContext context) {
            if (context.GlobalPosition != 0) return;

            await converting.Task.WaitAsync(Timeout, cancellationToken);
            // Checked by the test, as an exception here would only fail the subscription
            returned.TrySetResult(!returnAfterFailure || await Wait.Until(context.HasFailed, Timeout));
        }
    }

    [Test]
    [NotInParallel]
    public async Task PartitionTagIsKept() {
        using var listener = new ActivityListener();
        listener.ShouldListenTo = source => source.Name == EventuousDiagnostics.InstrumentationName;
        listener.Sample         = (ref _) => ActivitySamplingResult.AllDataAndRecorded;
        ActivitySource.AddActivityListener(listener);

        var raw    = await GetPartition(false);
        var mapped = await GetPartition(true);

        await Assert.That(raw).IsNotNull();
        await Assert.That(mapped).IsEqualTo(raw);

        return;

        static async Task<object?> GetPartition(bool useMap) {
            var handler = new Recorder();

            await using var provider = Direct(builder => {
                    builder.AddEventHandler(handler).WithPartitioning(10, _ => "some-key");

                    if (useMap) builder.UseEventMap(Map);
                }
            );

            await HandleAsync(provider, new V1(1));

            return handler.Partition;
        }
    }

    [Test]
    [NotInParallel]
    public async Task PartitionTagIsKeptInHandlerMetrics() {
        var partitions = new ConcurrentQueue<object?>();

        using var listener = new MeterListener();

        listener.InstrumentPublished = (instrument, meterListener) => {
            if (instrument.Name == SubscriptionMetrics.ProcessingRateName) meterListener.EnableMeasurementEvents(instrument);
        };

        listener.SetMeasurementEventCallback<double>((_, _, tags, _) => {
                var all = tags.ToArray().ToDictionary(x => x.Key, x => x.Value);

                if (all[SubscriptionMetrics.EventHandlerTag] is nameof(SecondHandler)) partitions.Enqueue(all.GetValueOrDefault(SubscriptionMetrics.PartitionIdTag));
            }
        );
        listener.Start();

        using var metrics = new SubscriptionMetrics([]);

        await Measure(false);
        await Measure(true);

        var measured = partitions.ToArray();
        await Assert.That(measured.Length).IsEqualTo(2);
        await Assert.That(measured[0]).IsNotNull();
        await Assert.That(measured[1]).IsEqualTo(measured[0]);

        return;

        static async Task Measure(bool useMap) {
            await using var provider = Direct(builder => {
                    builder.UseConsumer((_, _) => new HandlerConsumer(new TracedEventHandler(new SecondHandler()))).WithPartitioning(10, _ => "some-key");

                    if (useMap) builder.UseEventMap(Map);
                }
            );

            await HandleAsync(provider, new V1(1));
        }
    }

    [Test]
    public async Task StartFailsWithoutNames(CancellationToken cancellationToken) {
        await using var provider     = WithMapper(new());
        var             subscription = provider.GetRequiredService<DirectSub>();

        var exception = await Assert.That(async () => await Start(subscription, cancellationToken)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains(typeof(V1).FullName!);
        await Assert.That(subscription.Connects).IsEqualTo(0);
        await Assert.That(subscription.IsRunning).IsFalse();
    }

    [Test]
    public async Task StartsAfterNamesAreRegistered(CancellationToken cancellationToken) {
        var mapper = new TypeMapper();

        await using var provider     = WithMapper(mapper);
        var             subscription = provider.GetRequiredService<DirectSub>();

        await Assert.That(async () => await Start(subscription, cancellationToken)).Throws<InvalidOperationException>();

        Map.RegisterTypes(mapper);
        await Start(subscription, cancellationToken);

        await Assert.That(subscription.Connects).IsEqualTo(1);
        await Assert.That(subscription.IsRunning).IsTrue();
    }

    [Test]
    public async Task UsesMapperOfTheSerializer(CancellationToken cancellationToken) {
        // Types of this test only, as the default type mapper is shared
        var map = EventMap.Create(x => x.Read<SharedV1, D>("shared-v1", e => new(e.A)));
        map.RegisterTypes(TypeMap.Instance);

        await using var unregistered = WithMapper(new(), map);
        await Assert.That(async () => await Start(unregistered.GetRequiredService<DirectSub>(), cancellationToken)).Throws<InvalidOperationException>();

        var mapper = new TypeMapper();
        Map.RegisterTypes(mapper);

        await using var registered   = WithMapper(mapper);
        var             subscription = registered.GetRequiredService<DirectSub>();
        await Start(subscription, cancellationToken);

        await Assert.That(subscription.Connects).IsEqualTo(1);
    }

    [Test]
    public async Task OpaqueSerializerIsNotChecked(CancellationToken cancellationToken) {
        await using var provider = Direct(builder => builder
            .UseSerializer(_ => new OpaqueSerializer())
            .UseEventMap(Map)
            .AddEventHandler(new Recorder())
        );
        var subscription = provider.GetRequiredService<DirectSub>();

        await Start(subscription, cancellationToken);

        await Assert.That(subscription.Connects).IsEqualTo(1);
    }

    [Test]
    public async Task UnmappedSubscriptionIsNotChecked(CancellationToken cancellationToken) {
        await using var provider = Direct(builder => builder
            .UseSerializer(_ => new DefaultEventSerializer(new(), new TypeMapper()))
            .AddEventHandler(new Recorder())
        );
        var subscription = provider.GetRequiredService<DirectSub>();

        await Start(subscription, cancellationToken);

        await Assert.That(subscription.Connects).IsEqualTo(1);
    }

    [Test]
    public async Task UnknownNameStaysIgnoredInUnmappedSubscription(CancellationToken cancellationToken) {
        var mapper = new TypeMapper();
        Map.RegisterTypes(mapper);
        var mappedHandler = new Recorder();
        var rawHandler    = new Recorder();

        await using var mapped = WithMapper(mapper, handler: mappedHandler);
        await using var raw    = Direct(builder => builder.UseSerializer(_ => new DefaultEventSerializer(new(), new TypeMapper())).AddEventHandler(rawHandler));

        var mappedSubscription = mapped.GetRequiredService<DirectSub>();
        var rawSubscription    = raw.GetRequiredService<DirectSub>();
        await Start(mappedSubscription, cancellationToken);
        await Start(rawSubscription, cancellationToken);

        var data = """{"A":1}"""u8.ToArray();
        await mappedSubscription.Handle(Context(mappedSubscription.Deserialize("v1", data), 0, SubscriptionId, cancellationToken));
        var context = Context(rawSubscription.Deserialize("v1", data), 0, SubscriptionId, cancellationToken);
        await rawSubscription.Handle(context);

        await Assert.That(mappedHandler.Handled.Single()).IsEqualTo(new D(1));
        await Assert.That(rawHandler.Handled).IsEmpty();
        await Assert.That(context.WasIgnored()).IsTrue();
    }

    static ValueTask Start(DirectSub subscription, CancellationToken cancellationToken)
        => subscription.Subscribe(_ => { }, (_, _, _) => { }, cancellationToken);

    static ServiceProvider WithMapper(TypeMapper mapper, EventMap? map = null, IEventHandler? handler = null)
        => Direct(builder => builder
            .UseSerializer(_ => new DefaultEventSerializer(new(), mapper))
            .UseEventMap(map ?? Map)
            .AddEventHandler(handler ?? new Recorder())
        );

    static ServiceProvider Direct(Action<SubscriptionBuilder<DirectSub, DirectOptions>> configure)
        => new ServiceCollection().AddSubscription(SubscriptionId, configure).BuildServiceProvider();

    static ServiceProvider Checkpointed(bool throwOnError, ICheckpointStore store, IEventHandler handler, params object[] messages)
        => Checkpointed(throwOnError, store, handler, Map, _ => { }, messages);

    static ServiceProvider Checkpointed(
            bool                        throwOnError,
            ICheckpointStore            store,
            IEventHandler               handler,
            EventMap                    map,
            Action<SubscriptionBuilder> configure,
            params object[]             messages
        ) {
        var mapper = new TypeMapper();
        map.RegisterTypes(mapper);

        return new ServiceCollection()
            .AddSingleton(messages)
            .AddSubscription<PollingSub, PollingOptions>(
                SubscriptionId,
                builder => configure(builder
                    .Configure(x => {
                            x.ThrowOnError              = throwOnError;
                            x.CheckpointCommitBatchSize = 1;
                            x.RetryDelay                = TimeSpan.FromMinutes(1);
                        }
                    )
                    .UseSerializer(_ => new DefaultEventSerializer(new(), mapper))
                    .UseCheckpointStore(_ => store)
                    .UseEventMap(map)
                    .AddEventHandler(handler)
                )
            )
            .BuildServiceProvider();
    }

    static async Task<IMessageConsumeContext> Handle(IServiceProvider provider, object? message) {
        var context = Context(message, 0, SubscriptionId);
        await provider.GetRequiredService<DirectSub>().Handle(context);

        return context;
    }

    /// <summary>
    /// Handles the message on an async filter, and returns when it's acknowledged.
    /// </summary>
    static async Task HandleAsync(IServiceProvider provider, object message) {
        var settled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var context = new AsyncConsumeContext(
            Context(message, 0, SubscriptionId),
            _ => {
                settled.TrySetResult();

                return default;
            },
            (_, e) => {
                settled.TrySetException(e);

                return default;
            }
        );

        await provider.GetRequiredService<DirectSub>().Handle(context);
        await settled.Task.WaitAsync(Timeout);
    }

    static MessageConsumeContext Context(object? message, ulong position, string subscriptionId, CancellationToken cancellationToken = default)
        => new(
            Guid.NewGuid().ToString(),
            "stored-name",
            "application/json",
            "test-stream",
            position,
            position,
            position,
            position,
            DateTime.UtcNow,
            message,
            new(),
            subscriptionId,
            cancellationToken
        ) { LogContext = new(subscriptionId, NullLoggerFactory.Instance) };

    internal record V1(int A);

    internal record V2(int A);

    internal record D(int A);

    internal record Other(int A);

    internal record SharedV1(int A);

    sealed class OpaqueSerializer : IEventSerializer {
        public DeserializationResult DeserializeEvent(ReadOnlySpan<byte> data, string eventType, string contentType) => throw new NotSupportedException();

        public SerializationResult SerializeEvent(object evt) => throw new NotSupportedException();
    }

    sealed class Recorder : Eventuous.Subscriptions.EventHandler {
        public ConcurrentQueue<object> Handled   { get; } = new();
        public object?                 Partition { get; private set; }

        public Recorder() {
            On<V1>(Record);
            On<V2>(Record);
            On<D>(Record);
            On<Other>(Record);
        }

        ValueTask Record<T>(MessageConsumeContext<T> context) where T : class {
            Handled.Enqueue(context.Message);
            Partition = GetPartition(Activity.Current);

            return default;
        }

        // The handler has an activity of its own under the consumer's one
        static object? GetPartition(Activity? activity) {
            for (; activity != null; activity = activity.Parent) {
                if (activity.GetTagItem(TelemetryTags.Eventuous.Partition) is { } partition) return partition;
            }

            return null;
        }
    }

    sealed class SecondHandler : BaseEventHandler {
        public override ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) => new(EventHandlingStatus.Success);
    }

    /// <summary>
    /// Controls when the filters before the partitions get the control back.
    /// </summary>
    sealed class ReturnControl(Func<IMessageConsumeContext, Task> until) : ConsumeFilter<AsyncConsumeContext> {
        protected override async ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            await next!.Value.Send(context, next.Next);
            await until(context);
        }
    }

    sealed class RecordingConsumer : IMessageConsumer {
        public object? Received { get; private set; }

        public ValueTask Consume(IMessageConsumeContext context) {
            Received = context.Message;
            context.Ack<RecordingConsumer>();

            return default;
        }
    }

    /// <summary>
    /// Passes the context to the handler as is, unlike the default consumer.
    /// </summary>
    sealed class HandlerConsumer(IEventHandler handler) : IMessageConsumer {
        public async ValueTask Consume(IMessageConsumeContext context) {
            await handler.HandleEvent(context);
            context.Ack<HandlerConsumer>();
        }
    }

    sealed class RecordingFilter : ConsumeFilter<AsyncConsumeContext> {
        public object? Received { get; private set; }

        protected override ValueTask Send(AsyncConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            Received = context.Message;

            return next!.Value.Send(context, next.Next);
        }
    }

    record DirectOptions : SubscriptionOptions;

    class DirectSub(DirectOptions options, ConsumePipe consumePipe, IEventSerializer? eventSerializer = null)
        : EventSubscription<DirectOptions>(options, consumePipe, NullLoggerFactory.Instance, eventSerializer) {
        public ValueTask Handle(IMessageConsumeContext context) => Handler(context);

        public int Connects { get; private set; }

        public object? Deserialize(string eventType, byte[] data) => DeserializeData("application/json", eventType, data, "test-stream");

        protected override ValueTask Connect(SubscriptionRun run) {
            Connects++;

            return default;
        }
    }

    record PollingOptions : SubscriptionWithCheckpointOptions;

    /// <summary>
    /// Delivers the given messages once per run, starting from the first one.
    /// </summary>
    class PollingSub(PollingOptions options, ICheckpointStore checkpointStore, ConsumePipe consumePipe, IEventSerializer eventSerializer, object[] messages)
        : EventSubscriptionWithCheckpoint<PollingOptions>(
            options,
            checkpointStore,
            consumePipe,
            1,
            SubscriptionKind.All,
            NullLoggerFactory.Instance,
            eventSerializer,
            null
        ) {
        protected override ValueTask Connect(SubscriptionRun run) {
            var pumping = Task.Run(() => TransportPump.Run(run, () => Poll(run), "The pump ended while the connection was up"), CancellationToken.None);
            run.OnDisconnect(_ => new(pumping));

            return default;
        }

        async Task Poll(SubscriptionRun run) {
            for (var i = 0; i < messages.Length && !run.Token.IsCancellationRequested; i++) {
                var context = new MessageConsumeContext(
                    Guid.NewGuid().ToString(),
                    "stored-name",
                    "application/json",
                    "test-stream",
                    (ulong)i,
                    (ulong)i,
                    (ulong)i,
                    run.NextSequence(),
                    DateTime.UtcNow,
                    messages[i],
                    new(),
                    Options.SubscriptionId,
                    run.Token
                ) { LogContext = Log };

                await HandleInternal(run, context);
            }

            await run.Ended;
        }
    }
}
