using System.Collections.Concurrent;
using System.Diagnostics.Tracing;
using Eventuous.Diagnostics;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Consumers;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using Eventuous.Subscriptions.Registrations;
using Eventuous.TestHelpers.TUnit;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

// ReSharper disable AccessToDisposedClosure
// ReSharper disable ClassNeverInstantiated.Local
// ReSharper disable NotAccessedPositionalProperty.Local

namespace Eventuous.Tests.Subscriptions;

/// <summary>
/// Runs alone, as the event listener and the diagnostics switch affect the whole process.
/// </summary>
[NotInParallel]
public class HandledTypeWarningTests {
    const int NotRegistered = 2;
    const int Converted     = 3;

    static readonly EventMap Map = EventMap.Create(x => x.Read<V1, D>("v1", e => new(e.A)));

    [Test]
    [MatrixDataSource]
    public async Task NoWarningForMappedDomainEvent([Matrix(true, false)] bool composition, [Matrix(true, false)] bool diagnostics) {
        var warnings = await Resolve<D>(composition, diagnostics, builder => builder.UseEventMap(Map));

        await Assert.That(warnings).IsEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task WarnsAboutHandlerOfConvertedContract([Matrix(true, false)] bool composition, [Matrix(true, false)] bool diagnostics) {
        var warnings = await Resolve<V1>(composition, diagnostics, builder => builder.UseEventMap(Map));

        await Assert.That(warnings).HasCount(1);
        await Assert.That(warnings[0].Id).IsEqualTo(Converted);
        await Assert.That(warnings[0].Payload).IsEquivalentTo([typeof(V1).FullName!, typeof(D).FullName!]);
    }

    [Test]
    public async Task NoWarningIfAnotherReaderProducesIt() {
        var map = EventMap.Create(x => x
            .Read<V1, V2>("v1", e => new(e.A))
            .Read<V2, D>("v2", e => new(e.A))
        );

        await Assert.That(await Resolve<V2>(false, true, builder => builder.UseEventMap(map))).IsEmpty();
    }

    [Test]
    public async Task WarnsAboutUnknownTypeInMappedSubscription() {
        var warnings = await Resolve<Unknown>(false, true, builder => builder.UseEventMap(Map));

        await Assert.That(warnings).HasCount(1);
        await Assert.That(warnings[0].Id).IsEqualTo(NotRegistered);
        await Assert.That(warnings[0].Payload).IsEquivalentTo([nameof(Unknown)]);
    }

    [Test]
    public async Task UnmappedSubscriptionWarnsAsBefore() {
        using var warnings = new Warnings();

        // The warning is given right away, before the builder knows if there is a map
        var handler = new Handler<D>();

        await Assert.That(warnings.All.Single().Id).IsEqualTo(NotRegistered);

        await using var provider = new ServiceCollection()
            .AddSubscription<OuterSub, Options>("unmapped", builder => builder.AddEventHandler(handler).AddEventHandler<Handler<D>>())
            .BuildServiceProvider();
        provider.GetRequiredService<OuterSub>();

        await Assert.That(warnings.All.Select(x => x.Id)).IsEquivalentTo([NotRegistered, NotRegistered]);
    }

    [Test]
    public async Task OrderOfUseEventMapAndAddEventHandlerIsFree() {
        using var warnings = new Warnings();

        await using var provider = new ServiceCollection()
            .AddSubscription<OuterSub, Options>("mapped", builder => builder.AddEventHandler<Handler<D>>().UseEventMap(Map))
            .BuildServiceProvider();
        provider.GetRequiredService<OuterSub>();

        await Assert.That(warnings.All).IsEmpty();
    }

    [Test]
    public async Task HandlerCreatedWithCustomConsumerSeesMaps() {
        using var warnings = new Warnings();

        await using var provider = new ServiceCollection()
            .AddSubscription<OuterSub, Options>(
                "consumer",
                builder => builder.UseEventMap(Map).UseConsumer((_, _) => new DefaultConsumer([new Handler<D>()]))
            )
            .BuildServiceProvider();
        provider.GetRequiredService<OuterSub>();

        await Assert.That(warnings.All).IsEmpty();
    }

    [Test]
    public async Task NestedUnmappedSubscriptionHidesMaps() {
        using var warnings = new Warnings();

        var afterNested = -1;

        await using var provider = new ServiceCollection()
            .AddSubscription<InnerSub, Options>("inner", builder => builder.AddEventHandler<Handler<D>>())
            .AddSubscription<OuterSub, Options>(
                "outer",
                builder => builder
                    .UseEventMap(Map)
                    .AddEventHandler(sp => {
                            sp.GetRequiredService<InnerSub>();
                            afterNested = warnings.All.Count;

                            return new Handler<D>();
                        }
                    )
                    .AddEventHandler<Handler<D>>()
            )
            .BuildServiceProvider();
        provider.GetRequiredService<OuterSub>();

        await Assert.That(afterNested).IsEqualTo(1);
        await Assert.That(warnings.All.Select(x => x.Id)).IsEquivalentTo([NotRegistered]);
    }

    [Test]
    public async Task ScopeIsRestoredAfterException() {
        await using var provider = new ServiceCollection()
            .AddSubscription<OuterSub, Options>(
                "failing",
                builder => builder.UseEventMap(Map).AddEventHandler<Handler<D>>(_ => throw new InvalidOperationException("no handler"))
            )
            .BuildServiceProvider();

        Exception? exception = null;

        try {
            provider.GetRequiredService<OuterSub>();
        } catch (InvalidOperationException e) {
            exception = e;
        }

        // Read before anything is awaited, as the value belongs to the thread
        var current = VisibleEventMaps.Current;

        await Assert.That(exception).IsNotNull();
        await Assert.That(current).IsNull();
    }

    static async Task<List<Warning>> Resolve<T>(bool composition, bool diagnostics, Action<SubscriptionBuilder> configure) where T : class {
        var enabled = EventuousDiagnostics.Enabled;

        try {
            if (diagnostics) EventuousDiagnostics.Enable();
            else EventuousDiagnostics.Disable();

            using var warnings = new Warnings();

            await using var provider = new ServiceCollection()
                .AddSubscription<OuterSub, Options>(
                    "mapped",
                    builder => {
                        configure(builder);

                        if (composition) builder.AddCompositionEventHandler<Handler<T>, Wrapper>(inner => new(inner));
                        else builder.AddEventHandler<Handler<T>>();
                    }
                )
                .BuildServiceProvider();

            provider.GetRequiredService<OuterSub>();

            return [.. warnings.All];
        } finally {
            if (enabled) EventuousDiagnostics.Enable();
            else EventuousDiagnostics.Disable();
        }
    }

    record V1(int A);

    record V2(int A);

    record D(int A);

    record Unknown;

    record Warning(int Id, string[] Payload);

    sealed class Warnings : IDisposable {
        readonly TestEventListener _listener;

        public ConcurrentQueue<Warning> All { get; } = new();

        public Warnings() => _listener = new(Collect, "eventuous-subscription");

        void Collect(EventWrittenEventArgs args) {
            if (args.EventId is NotRegistered or Converted) All.Enqueue(new(args.EventId, [.. args.Payload!.Select(x => (string)x!)]));
        }

        public void Dispose() => _listener.Dispose();
    }

    sealed class Handler<T> : Eventuous.Subscriptions.EventHandler where T : class {
        // A mapper of its own, as other tests can change the default one
        public Handler() : base(new TypeMapper()) => On<T>(_ => default);
    }

    sealed class Wrapper(IEventHandler inner) : BaseEventHandler {
        public override ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext context) => inner.HandleEvent(context);
    }

    record Options : SubscriptionOptions;

    class OuterSub(Options options, ConsumePipe consumePipe) : EventSubscription<Options>(options, consumePipe, NullLoggerFactory.Instance, null) {
        protected override ValueTask Connect(SubscriptionRun run) => default;
    }

    class InnerSub(Options options, ConsumePipe consumePipe) : EventSubscription<Options>(options, consumePipe, NullLoggerFactory.Instance, null) {
        protected override ValueTask Connect(SubscriptionRun run) => default;
    }
}
