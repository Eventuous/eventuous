using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using Microsoft.Extensions.Logging.Abstractions;

// ReSharper disable NotAccessedPositionalProperty.Local

namespace Eventuous.Tests.Subscriptions;

public class EventMapFilterTests {
    [Test]
    public async Task PassesConvertedMessage() {
        var received = await Send(Context(new V1(1)));

        await Assert.That(received!.Message).IsEqualTo(new D(1));
        await Assert.That(((WrappedConsumeContext)received).Message).IsEqualTo(new D(1));
    }

    [Test]
    public async Task KeepsOriginalContextData() {
        var original = Context(new V1(1));
        original.Items.AddItem("key", "value");

        var received = (await Send(original))!;

        await Assert.That(received).IsNotSameReferenceAs(original);
        await Assert.That(received.MessageType).IsEqualTo("v1");
        await Assert.That(received.MessageId).IsEqualTo(original.MessageId);
        await Assert.That(received.Metadata).IsSameReferenceAs(original.Metadata);
        await Assert.That(received.Stream).IsEqualTo(original.Stream);
        await Assert.That(received.EventNumber).IsEqualTo(1UL);
        await Assert.That(received.StreamPosition).IsEqualTo(2UL);
        await Assert.That(received.GlobalPosition).IsEqualTo(3UL);
        await Assert.That(received.Sequence).IsEqualTo(4UL);
        await Assert.That(received.Items).IsSameReferenceAs(original.Items);
        await Assert.That(received.HandlingResults).IsSameReferenceAs(original.HandlingResults);
    }

    [Test]
    public async Task PassesOriginalContextIfUnchanged() {
        var original = Context(new Other(1));

        await Assert.That(await Send(original)).IsSameReferenceAs(original);
    }

    [Test]
    public async Task ConversionFailureIsRecordedOnce() {
        var original = Context(new V1(-1));

        var received = await Send(original);

        await Assert.That(received).IsNull();
        await Assert.That(original.HandlingResults.GetResultsOf(EventHandlingStatus.Failure).Count()).IsEqualTo(1);
        await Assert.That(original.HandlingResults.GetException()).IsTypeOf<EventMappingException>();
    }

    [Test]
    public async Task KeepsAsyncContextReachable() {
        var original = new AsyncConsumeContext(Context(new V1(1)), _ => default, (_, _) => default);

        var received = await Send(original);

        await Assert.That(received!.Message).IsEqualTo(new D(1));
        await Assert.That(received.GetContext<AsyncConsumeContext>()).IsSameReferenceAs(original);
    }

    static async Task<IMessageConsumeContext?> Send(IMessageConsumeContext context) {
        var maps = new EventMapSet();

        maps.Add(EventMap.Create(x => x.Read<V1, D>("v1", e => e.A < 0 ? throw new InvalidOperationException("negative") : new(e.A))));

        var recorder = new ContextRecorder();
        await new ConsumePipe().AddFilterLast(new EventMapFilter(maps)).AddFilterLast(recorder).Send(context);

        return recorder.Received;
    }

    static MessageConsumeContext Context(object message)
        => new("id", "v1", "application/json", "stream", 1, 2, 3, 4, DateTime.UtcNow, message, new(), "map-filter", CancellationToken.None) {
            LogContext = new("map-filter", NullLoggerFactory.Instance)
        };

    record V1(int A);

    record D(int A);

    record Other(int A);

    sealed class ContextRecorder : ConsumeFilter<IMessageConsumeContext> {
        public IMessageConsumeContext? Received { get; private set; }

        protected override ValueTask Send(IMessageConsumeContext context, LinkedListNode<IConsumeFilter>? next) {
            Received = context;

            return default;
        }
    }
}
