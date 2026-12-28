// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json.Serialization;
using Eventuous.Subscriptions;
using Eventuous.Subscriptions.Context;
using Eventuous.Subscriptions.Filters;
using Eventuous.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;
using EventHandler = Eventuous.Subscriptions.EventHandler;

namespace Eventuous.Tests.DependencyInjection;

public partial class SubscriptionEventMapTests {
    static readonly EventMap Map = EventMap.Create(m => {
            m.Map<Refunded, RefundV2>("refunded.v2", e => new(e.Amount), e => new(e.Amount));
            m.Read<RefundV1, Refunded>("refunded.v1", e => new(e.Cents / 100m));
        }
    );

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task NamesFromAddPersistenceAreEnough(bool persistenceFirst) {
        var handler = new Recorder();

        using var host = CreateHost(services => {
                if (persistenceFirst) AddPersistence(services);
                services.AddSubscription<TestSub, TestOptions>("mapped", builder => builder.UseEventMap(Map).AddEventHandler(handler));
                if (!persistenceFirst) AddPersistence(services);
            }
        );
        await host.StartAsync();

        await host.Services.GetRequiredService<TestSub>().Receive("refunded.v1", """{"Cents":150}""");
        await host.Services.GetRequiredService<TestSub>().Receive("refunded.v2", """{"Amount":2.5}""");
        await host.StopAsync();

        handler.Handled.ShouldBe([new Refunded(1.5m), new Refunded(2.5m)]);
    }

    [Test]
    public async Task UnmappedSubscriptionIgnoresDeclaredMaps() {
        var handler = new Recorder();

        using var host = CreateHost(services => {
                AddPersistence(services);
                services.AddSubscription<TestSub, TestOptions>("raw", builder => builder.AddEventHandler(handler));
            }
        );
        await host.StartAsync();

        await host.Services.GetRequiredService<TestSub>().Receive("refunded.v1", """{"Cents":150}""");
        await host.StopAsync();

        handler.Handled.ShouldBe([new RefundV1(150)]);
    }

    static void AddPersistence(IServiceCollection services)
        => services.AddEventStore<InMemoryEventStore>().AddPersistence<RefundState>(Map);

    // The type mapper isn't the shared one, so only this host can register the names
    static IHost CreateHost(Action<IServiceCollection> configure) {
        var mapper = new TypeMapper();

        return new HostBuilder()
            .ConfigureServices(services => {
                    services.AddSingleton<ITypeMapper>(mapper);
                    services.AddSingleton<IEventSerializer>(new DefaultStaticEventSerializer(RefundJson.Default, mapper));
                    configure(services);
                }
            )
            .Build();
    }

    internal record Refunded(decimal Amount);

    internal record RefundV1(long Cents);

    internal record RefundV2(decimal Amount);

    record RefundState : State<RefundState> {
        public RefundState() => On<Refunded>((state, _) => state);
    }

    [JsonSerializable(typeof(RefundV1))]
    [JsonSerializable(typeof(RefundV2))]
    partial class RefundJson : JsonSerializerContext;

    sealed class Recorder : EventHandler {
        public List<object> Handled { get; } = [];

        public Recorder() {
            On<Refunded>(Record);
            On<RefundV1>(Record);
            On<RefundV2>(Record);
        }

        ValueTask Record<T>(MessageConsumeContext<T> context) where T : class {
            Handled.Add(context.Message);

            return default;
        }
    }

    record TestOptions : SubscriptionOptions;

    class TestSub(TestOptions options, ConsumePipe consumePipe, IEventSerializer serializer)
        : EventSubscription<TestOptions>(options, consumePipe, null, serializer) {
        protected override ValueTask Connect(SubscriptionRun run) => default;

        public ValueTask Receive(string eventType, string json) {
            var payload = DeserializeData("application/json", eventType, System.Text.Encoding.UTF8.GetBytes(json), "Refund-1");

            return Handler(
                new MessageConsumeContext(
                    Guid.NewGuid().ToString(),
                    eventType,
                    "application/json",
                    "Refund-1",
                    0,
                    0,
                    0,
                    0,
                    DateTime.UtcNow,
                    payload,
                    null,
                    SubscriptionId,
                    CancellationToken.None
                ) { LogContext = Log }
            );
        }
    }
}
