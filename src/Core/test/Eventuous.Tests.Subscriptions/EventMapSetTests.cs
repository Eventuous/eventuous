using System.Diagnostics.CodeAnalysis;
using Eventuous.Subscriptions;

// ReSharper disable NotAccessedPositionalProperty.Local

namespace Eventuous.Tests.Subscriptions;

public class EventMapSetTests {
    const string SubscriptionId = "map-set";

    [Test]
    public async Task ConvertsUsingAnyMap() {
        var set = Set(
            EventMap.Create(x => x.Read<V1, D>("v1", e => new(e.A))),
            EventMap.Create(x => x.Read<V2, Other>("v2", e => new(e.A)))
        );

        await Assert.That(set.ToDomain(new V1(1))).IsEqualTo(new D(1));
        await Assert.That(set.ToDomain(new V2(2))).IsEqualTo(new Other(2));
        await Assert.That(set.Produces(typeof(D))).IsTrue();
        await Assert.That(set.Produces(typeof(Other))).IsTrue();
        await Assert.That(set.Produces(typeof(V1))).IsFalse();
        await Assert.That(set.GetConvertedType(typeof(V1))).IsEqualTo(typeof(D));
        await Assert.That(set.GetConvertedType(typeof(D))).IsNull();
    }

    [Test]
    public async Task ReturnsUnknownMessageUnchanged() {
        var set     = Set(V1Map());
        var message = new Other(1);

        await Assert.That(set.ToDomain(message)).IsSameReferenceAs(message);
    }

    [Test]
    public async Task DoesNotChainAcrossMaps() {
        var set = Set(
            EventMap.Create(x => x.Read<V1, V2>("v1", e => new(e.A))),
            EventMap.Create(x => x.Read<V2, D>("v2", e => new(e.A)))
        );

        await Assert.That(set.ToDomain(new V1(1))).IsEqualTo(new V2(1));
    }

    [Test]
    public async Task AcceptsTheSameMapTwice() {
        var map = V1Map();
        var set = Set(map, map);

        await Assert.That(set.ToDomain(new V1(1))).IsEqualTo(new D(1));
    }

    [Test]
    public async Task AcceptsSharedRuleWithoutConverter() {
        var set     = Set(EventMap.Create(x => x.Map<D>("d")), EventMap.Create(x => x.Map<D>("d")));
        var message = new D(1);

        await Assert.That(set.ToDomain(message)).IsSameReferenceAs(message);
        await Assert.That(set.Produces(typeof(D))).IsTrue();
        await Assert.That(set.GetConvertedType(typeof(D))).IsNull();
    }

    [Test]
    public async Task RejectsTwoReadersOfOneType() {
        var set    = Set(V1Map());
        var second = EventMap.Create(x => x.Read<V1, Other>("v1", e => new(e.A)));

        var exception = await Assert.That(() => set.Add(second)).Throws<ArgumentException>();

        await Assert.That(exception!.Message).Contains(typeof(V1).FullName!);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task RejectsConverterNextToUnchangedRule(bool converterFirst) {
        var unchanged = EventMap.Create(x => x.Map<D>("d"));
        var converted = EventMap.Create(x => x.Read<D, D>("d", e => e));

        var set = Set(converterFirst ? converted : unchanged);

        await Assert.That(() => set.Add(converterFirst ? unchanged : converted)).Throws<ArgumentException>();
    }

    [Test]
    public async Task RejectedMapLeavesTheSetUnchanged() {
        var set = Set(V1Map());

        var second = EventMap.Create(x => x
            .Read<V2, Other>("v2", e => new(e.A))
            .Read<V1, Other>("v1", e => new(e.A))
        );

        await Assert.That(() => set.Add(second)).Throws<ArgumentException>();

        var message = new V2(2);

        await Assert.That(set.ToDomain(new V1(1))).IsEqualTo(new D(1));
        await Assert.That(set.ToDomain(message)).IsSameReferenceAs(message);
        await Assert.That(set.Produces(typeof(Other))).IsFalse();
    }

    [Test]
    public async Task VerifyNamesAcceptsRegisteredNames() {
        var map    = V1Map();
        var mapper = new TypeMapper();
        map.RegisterTypes(mapper);

        await Assert.That(() => Set(map).VerifyNames(mapper, SubscriptionId)).ThrowsNothing();
    }

    [Test]
    public async Task VerifyNamesRejectsMissingName() {
        var exception = await Assert.That(() => Set(V1Map()).VerifyNames(new TypeMapper(), SubscriptionId)).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains(typeof(V1).FullName!);
        await Assert.That(exception.Message).Contains(SubscriptionId);
        await Assert.That(exception.Message).Contains("RegisterTypes");
    }

    [Test]
    public async Task VerifyNamesRejectsAnotherName() {
        var mapper = new TypeMapper();
        mapper.AddType<V1>("old");

        await Assert.That(() => Set(V1Map()).VerifyNames(mapper, SubscriptionId)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task VerifyNamesRejectsOneWayMapper()
        => await Assert.That(() => Set(V1Map()).VerifyNames(new OneWayMapper(), SubscriptionId)).Throws<InvalidOperationException>();

    [Test]
    public async Task VerifyNamesRejectsNamelessUnknown() {
        var map = EventMap.Create(x => x.Read<V1, D>(e => new(e.A)));

        await Assert.That(() => Set(map).VerifyNames(new TypeMapper(), SubscriptionId)).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task VerifyNamesDoesNotChangeMapper() {
        var mapper = new TypeMapper();

        await Assert.That(() => Set(V1Map()).VerifyNames(mapper, SubscriptionId)).Throws<InvalidOperationException>();
        await Assert.That(mapper.TryGetTypeName(typeof(V1), out _)).IsFalse();
    }

    static EventMap V1Map() => EventMap.Create(x => x.Read<V1, D>("v1", e => new(e.A)));

    static EventMapSet Set(params EventMap[] maps) {
        var set = new EventMapSet();

        foreach (var map in maps) set.Add(map);

        return set;
    }

    record V1(int A);

    record V2(int A);

    record D(int A);

    record Other(int A);

    sealed class OneWayMapper : ITypeMapper {
        public bool TryGetTypeName(Type type, [NotNullWhen(true)] out string? typeName) {
            typeName = "v1";

            return true;
        }

        public bool TryGetType(string typeName, [NotNullWhen(true)] out Type? type) {
            type = null;

            return false;
        }
    }
}
