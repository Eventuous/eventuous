using System.Collections.Concurrent;
using Eventuous.KurrentDB.Producers;
using Eventuous.KurrentDB.Subscriptions;
using Eventuous.Producers;
using Eventuous.Subscriptions.Context;
using Eventuous.TestHelpers.TUnit;
using Eventuous.Tests.Subscriptions.Base;
using Microsoft.Extensions.DependencyInjection;
using StreamSubscription = Eventuous.KurrentDB.Subscriptions.StreamSubscription;

// ReSharper disable MethodHasAsyncOverload

namespace Eventuous.Tests.KurrentDB.Subscriptions;

public class StreamSubscriptionWithLinksTests : StoreFixture {
    const string SubId = "Test";

    readonly List<Checkpoint> _checkpoints = [];
    readonly string           _prefix      = $"{Faker.Commerce.ProductAdjective()}{Faker.Commerce.Product()}";

    public StreamSubscriptionWithLinksTests() : base(LogLevel.Information) {
        AutoStart = false;
        TypeMapper.AddType<TestEvent>(TestEvent.TypeName);
    }

    [Test]
    [Category("Special cases")]
    public async Task ShouldHandleAllEventsFromStart() {
        await Start();
        await Execute(1000, null);
    }

    [Test]
    [Category("Special cases")]
    public async Task ShouldHandleHalfOfTheEvents(CancellationToken cancellationToken) {
        const int count         = 1000;
        const int expectedCount = count / 2;

        var checkpointStore = Provider.GetRequiredService<NoOpCheckpointStore>();
        await checkpointStore.StoreCheckpoint(new(SubId, expectedCount - 1), true, cancellationToken);

        await Start();
        await Execute(count, expectedCount);
    }

    async Task Execute(int count, ulong? expectedCount) {
        var events = await Seed(Provider, count);
        await WaitForCheckpoint(count, 10.Seconds());
        await ValidateProcessed(Provider, expectedCount == null ? events : events.Skip((int)expectedCount.Value));
        await ValidateCheckpoint(count);
    }

    async Task<List<TestEvent>> Seed(IServiceProvider provider, int count) {
        TypeMap.Instance.AddType<TestEvent>(TestEvent.TypeName);
        var producer = provider.GetRequiredService<KurrentDBProducer>();
        // The default deadline is too short for a server that is busy with other tests
        var options = new KurrentDBProduceOptions { Deadline = TimeSpan.FromMinutes(1) };

        TestContext.Current?.OutputWriter.WriteLine("Producing events...");

        var events = new List<TestEvent>();

        for (var i = 0; i < count; i++) {
            var evt    = new TestEvent(Guid.NewGuid().ToString(), i);
            var stream = new StreamName($"{_prefix}-{Guid.NewGuid():N}");
            await producer.Produce(stream, evt, null, options);
            events.Add(evt);
        }

        TestContext.Current?.OutputWriter.WriteLine("Producing complete");

        return events;
    }

    static async Task ValidateProcessed(IServiceProvider provider, IEnumerable<TestEvent> events) {
        var handler = provider.GetRequiredKeyedService<TestHandler>(SubId);
        TestContext.Current?.OutputWriter.WriteLine($"Processed {handler.Handled.Count} events");

        var handled = handler.Handled.Cast<TestEvent>().ToList();
        foreach (var evt in events) {
            await Assert.That(handled).Contains(evt);
        }
    }

    async Task ValidateCheckpoint(int count) {
        await Assert.That(_checkpoints).IsNotEmpty();
        // _checkpoints.Count.Should().BeGreaterThan(0);
        // _checkpoints.Skip(1).Select(x => x.Position).Should().NotContain(0);
        // _checkpoints.Last().Position.Should().Be((ulong)(count - 1));
        await Assert.That(_checkpoints.Skip(1).Select(x => x.Position)).DoesNotContain((ulong?)0);
        await Assert.That(_checkpoints.Last().Position).IsEqualTo((ulong)(count - 1));
    }

    async Task WaitForCheckpoint(int count, TimeSpan deadline) {
        using var source = new CancellationTokenSource(deadline);

        var expected = (ulong)(count - 1);

        try {
            while (!source.IsCancellationRequested) {
                var last = _checkpoints.LastOrDefault().Position;

                if (last >= expected) {
                    return;
                }

                await Task.Delay(500, source.Token);
            }
        } catch (OperationCanceledException) {
            TestContext.Current?.OutputWriter.WriteLine("Deadline exceeded");
        }
    }

    // ReSharper disable once ClassNeverInstantiated.Local
    class TestHandler(ILogger<TestHandler> logger) : BaseEventHandler {
        public ConcurrentBag<object> Handled { get; } = [];

        public override ValueTask<EventHandlingStatus> HandleEvent(IMessageConsumeContext ctx) {
            Handled.Add(ctx.Message!);

            logger.LogDebug("Handled event from {Stream} at {Position}", ctx.Stream, ctx.StreamPosition);

            return ValueTask.FromResult(EventHandlingStatus.Success);
        }
    }

    protected override void SetupServices(IServiceCollection services) {
        base.SetupServices(services);
        services.AddProducer<KurrentDBProducer>();

        services
            .AddSubscription<StreamSubscription, StreamSubscriptionOptions>(
                SubId,
                builder => builder
                    .Configure(
                        x => {
                            x.StreamName       = new($"$ce-{_prefix}");
                            x.ConcurrencyLimit = 5;
                            x.ResolveLinkTos   = true;
                        }
                    )
                    .AddEventHandler<TestHandler>()
            );
        var checkpointStore = new NoOpCheckpointStore();
        checkpointStore.CheckpointStored += CheckpointStoreOnCheckpointStored;
        services.AddSingleton(checkpointStore);
        services.AddSingleton<ICheckpointStore>(sp => sp.GetRequiredService<NoOpCheckpointStore>());

        return;

        void CheckpointStoreOnCheckpointStored(object? sender, Checkpoint e) {
            TestContext.Current?.OutputWriter.WriteLine($"Stored checkpoint {e.Id}: {e.Position}");
            _checkpoints.Add(e);
        }
    }
}
