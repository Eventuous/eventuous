// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Eventuous.Sut.Domain.Accounts;
using static Eventuous.DeserializationResult;

namespace Eventuous.Tests;

public partial class EventMapTests {
    static readonly EventMap Map = AccountEventMap.Create();

    static readonly Deposited Deposit = new(new Money(12.50m));

    [Test]
    public async Task ShouldReadAllStoredVersions() {
        await Assert.That(Map.ToDomain(new DepositV1(1250))).IsEqualTo(Deposit);
        await Assert.That(Map.ToDomain(new DepositV2(12.50m))).IsEqualTo(Deposit);
        await Assert.That(Map.ToDomain(new BalanceV1(12.50m))).IsEqualTo(new BalanceBroughtForward(new Money(12.50m)));
    }

    [Test]
    public async Task ShouldWriteCurrentVersion() {
        await Assert.That(Map.ToStored(Deposit)).IsEqualTo(new DepositV2(12.50m));
        await Assert.That(Map.ToStored(new DayClosed())).IsEqualTo(new DayClosed());
    }

    [Test]
    public async Task ShouldPassThroughTypesWithoutRules() {
        var passThrough = new Unmapped();

        await Assert.That(Map.ToStored(passThrough)).IsSameReferenceAs(passThrough);
        await Assert.That(Map.ToDomain(passThrough)).IsSameReferenceAs(passThrough);
        await Assert.That(Map.CanWrite(typeof(Unmapped))).IsFalse();
        await Assert.That(Map.Produces(typeof(Unmapped))).IsFalse();
    }

    [Test]
    public async Task ShouldReportWritersAndReaders() {
        await Assert.That(Map.CanWrite(typeof(Deposited))).IsTrue();
        await Assert.That(Map.Produces(typeof(Deposited))).IsTrue();
        await Assert.That(Map.CanWrite(typeof(DayClosed))).IsTrue();
        await Assert.That(Map.Produces(typeof(DayClosed))).IsTrue();
        await Assert.That(Map.CanWrite(typeof(DepositV2))).IsFalse();
        await Assert.That(Map.Produces(typeof(DepositV2))).IsFalse();
    }

    [Test]
    public async Task ShouldNotChainConversions() {
        var map = EventMap.Create(m => {
                m.Read<DepositV1, DepositV2>(e => new(e.Cents / 100m));
                m.Read<DepositV2, Deposited>(e => new(new Money(e.Amount)));
            }
        );

        await Assert.That(map.ToDomain(new DepositV1(1250))).IsEqualTo(new DepositV2(12.50m));
    }

    [Test]
    public async Task ShouldRejectBlankName()
        => await Assert.That(() => EventMap.Create(m => m.Map<DayClosed>(" "))).Throws<ArgumentException>();

    // The analyzer reports these conflicts too
#pragma warning disable EVTC002
    [Test]
    public async Task ShouldRejectNameOnTwoStoredTypes()
        => await Assert.That(() => EventMap.Create(m => {
                    m.Map<DayClosed>("x");
                    m.Map<PeriodOpened>("x");
                }
            )
        ).Throws<ArgumentException>();

    [Test]
    public async Task ShouldRejectTwoNamesOnStoredType()
        => await Assert.That(() => EventMap.Create(m => {
                    m.Map<DayClosed>("x");
                    m.Map<DayClosed>("y");
                }
            )
        ).Throws<ArgumentException>();
#pragma warning restore EVTC002

    [Test]
    public async Task ShouldRejectCompetingWriters()
        => await Assert.That(() => EventMap.Create(m => {
                    m.Map<Deposited, DepositV2>(e => new(e.Amount.Value), e => new(new Money(e.Amount)));
                    m.Map<Deposited, DepositV1>(e => new((long)(e.Amount.Value * 100)), e => new(new Money(e.Cents / 100m)));
                }
            )
        ).Throws<ArgumentException>();

    [Test]
    public async Task ShouldRejectCompetingReaders()
        => await Assert.That(() => EventMap.Create(m => {
                    m.Map<Deposited, DepositV2>(e => new(e.Amount.Value), e => new(new Money(e.Amount)));
                    m.Read<DepositV2, Deposited>(e => new(new Money(e.Amount)));
                }
            )
        ).Throws<ArgumentException>();

    [Test]
    public async Task ShouldRejectRuleWritingIdentityMappedType()
        => await Assert.That(() => EventMap.Create(m => {
                    m.Map<DayClosed>("x");
                    m.Map<DayClosed, Unmapped>(_ => new(), _ => new());
                }
            )
        ).Throws<ArgumentException>();

    [Test]
    public async Task ShouldRejectRuleReadingIdentityMappedType()
        => await Assert.That(() => EventMap.Create(m => {
                    m.Read<DayClosed, Unmapped>(_ => new());
                    m.Map<DayClosed>("x");
                }
            )
        ).Throws<ArgumentException>();

    [Test]
    public async Task ShouldAcceptRepeatedIdentityRule() {
        var map = EventMap.Create(m => {
                m.Map<DayClosed>("x");
                m.Map<DayClosed>("x");
            }
        );

        await Assert.That(map.CanWrite(typeof(DayClosed))).IsTrue();
    }

    [Test]
    public async Task ShouldNotWriteReadOnlyType() {
        var map = EventMap.Create(m => m.Read<DepositV1, Deposited>(e => new(new Money(e.Cents / 100m))));

        var exception = await Assert.That(() => map.ToStored(Deposit)).Throws<EventMappingException>();

        await Assert.That(exception!.Message).Contains(typeof(Deposited).FullName!);
        await Assert.That(exception.Message).Contains(typeof(DepositV1).FullName!);
    }

    [Test]
    public async Task ShouldNotWriteStoredContractAsDomainEvent() {
        await AssertRejected(Map, new DepositV1(1250), typeof(Deposited));
        await AssertRejected(Map, new DepositV2(12.50m), typeof(Deposited));
        await AssertRejected(Map, new BalanceV1(12.50m), typeof(BalanceBroughtForward));

        // The contract is also produced by reading an older one, but it still isn't what the state gets
        var chain = EventMap.Create(m => {
                m.Read<DepositV1, DepositV2>(e => new(e.Cents / 100m));
                m.Read<DepositV2, Deposited>(e => new(new Money(e.Amount)));
            }
        );
        await AssertRejected(chain, new DepositV2(12.50m), typeof(Deposited));

        return;

        static async Task AssertRejected(EventMap map, object contract, Type domainType) {
            var exception = await Assert.That(() => map.ToStored(contract)).Throws<EventMappingException>();

            await Assert.That(exception!.Message).Contains(contract.GetType().FullName!);
            await Assert.That(exception.Message).Contains($"emit {domainType.FullName} instead");
        }
    }

    [Test]
    public async Task ShouldWriteStoredContractThatHasOwnWriter() {
        var map = EventMap.Create(m => {
                m.Map<Deposited, DepositV2>(e => new(e.Amount.Value), e => new(new Money(e.Amount)));
                m.Map<DepositV2, DepositV1>(e => new((long)(e.Amount * 100)), e => new(e.Cents / 100m));
            }
        );

        await Assert.That(map.ToStored(new DepositV2(12.50m))).IsEqualTo(new DepositV1(1250));
    }

    [Test]
    public async Task ShouldFailWhenConverterReturnsNull() {
        var map = EventMap.Create(m => m.Map<Deposited, DepositV2>(_ => null!, _ => null!));

        var write = await Assert.That(() => map.ToStored(Deposit)).Throws<EventMappingException>();
        var read  = await Assert.That(() => map.ToDomain(new DepositV2(1))).Throws<EventMappingException>();

        await Assert.That(write!.Message).Contains(typeof(Deposited).FullName!);
        await Assert.That(write.Message).Contains(typeof(DepositV2).FullName!);
        await Assert.That(read!.Message).Contains(typeof(Deposited).FullName!);
        await Assert.That(read.Message).Contains(typeof(DepositV2).FullName!);
    }

    [Test]
    public async Task ShouldWrapConverterException() {
        var error = new FormatException("broken");
        var map   = EventMap.Create(m => m.Map<Deposited, DepositV2>(_ => throw error, _ => throw error));

        var write = await Assert.That(() => map.ToStored(Deposit)).Throws<EventMappingException>();
        var read  = await Assert.That(() => map.ToDomain(new DepositV2(1))).Throws<EventMappingException>();

        await Assert.That(write!.InnerException).IsSameReferenceAs(error);
        await Assert.That(write.Message).Contains(typeof(DepositV2).FullName!);
        await Assert.That(read!.InnerException).IsSameReferenceAs(error);
        await Assert.That(read.Message).Contains(typeof(Deposited).FullName!);
    }

    [Test]
    public async Task ShouldRejectStoredSubtypeFromConverter() {
        var map = EventMap.Create(m => m.Map<Deposited, DepositV2>(e => new DerivedDepositV2(e.Amount.Value), e => new(new Money(e.Amount))));

        var exception = await Assert.That(() => map.ToStored(Deposit)).Throws<EventMappingException>();

        await Assert.That(exception!.Message).Contains(typeof(Deposited).FullName!);
        await Assert.That(exception.Message).Contains($"{typeof(DepositV2).FullName}:");
        await Assert.That(exception.Message).Contains(typeof(DerivedDepositV2).FullName!);
    }

    [Test]
    public async Task ShouldRejectDomainSubtypeFromConverter() {
        var map = EventMap.Create(m => m.Read<DepositV2, Deposited>(e => new DerivedDeposited(new Money(e.Amount))));

        var exception = await Assert.That(() => map.ToDomain(new DepositV2(1))).Throws<EventMappingException>();

        await Assert.That(exception!.Message).Contains(typeof(DepositV2).FullName!);
        await Assert.That(exception.Message).Contains($"{typeof(Deposited).FullName}:");
        await Assert.That(exception.Message).Contains(typeof(DerivedDeposited).FullName!);
    }

    [Test]
    public async Task ShouldRegisterStoredTypes() {
        var mapper = new TypeMapper();

        Map.RegisterTypes(mapper);

        await Assert.That(mapper.GetType("account.deposited.v2")).IsEqualTo(typeof(DepositV2));
        await Assert.That(mapper.GetType("account.deposited.v1")).IsEqualTo(typeof(DepositV1));
        await Assert.That(mapper.GetType("account.day-closed.v1")).IsEqualTo(typeof(DayClosed));
        await Assert.That(mapper.TryGetTypeName<Deposited>(out _)).IsFalse();
    }

    [Test]
    public async Task ShouldAcceptRepeatedRegistration() {
        var mapper = new TypeMapper();

        Map.RegisterTypes(mapper);
        Map.RegisterTypes(mapper);
        EventMap.Create(m => m.Map<DayClosed>("account.day-closed.v1")).RegisterTypes(mapper);

        await Assert.That(mapper.GetTypeName<DayClosed>()).IsEqualTo("account.day-closed.v1");
    }

    [Test]
    public async Task ShouldRejectNameTakenByAnotherMap() {
        var mapper = new TypeMapper();
        Map.RegisterTypes(mapper);
        var other = EventMap.Create(m => m.Map<Unmapped>("account.day-closed.v1"));

        await Assert.That(() => other.RegisterTypes(mapper)).Throws<ArgumentException>();
    }

    [Test]
    public async Task ShouldVerifyReadOnlyMapper() {
        var map = EventMap.Create(m => m.Map<DayClosed>("x"));

        var agreeing  = new ReadOnlyMapper(new() { [typeof(DayClosed)] = "x" }, new() { ["x"] = typeof(DayClosed) });
        var wrongName = new ReadOnlyMapper(new() { [typeof(DayClosed)] = "y" }, new() { ["x"] = typeof(DayClosed) });
        var wrongType = new ReadOnlyMapper(new() { [typeof(DayClosed)] = "x" }, new() { ["x"] = typeof(Unmapped) });

        await Assert.That(() => map.RegisterTypes(agreeing)).ThrowsNothing();
        await Assert.That(() => map.RegisterTypes(wrongName)).Throws<ArgumentException>();
        await Assert.That(() => map.RegisterTypes(wrongType)).Throws<ArgumentException>();
    }

    [Test]
    public async Task ShouldVerifyReadOnlyMapperForNamelessRule() {
        var map = EventMap.Create(m => m.Read<DepositV1, Deposited>(e => new(new Money(e.Cents / 100m))));

        var agreeing = new ReadOnlyMapper(new() { [typeof(DepositV1)] = "x" }, new() { ["x"] = typeof(DepositV1) });
        var missing  = new ReadOnlyMapper(new(), new());
        var oneWay   = new ReadOnlyMapper(new() { [typeof(DepositV1)] = "x" }, new());

        await Assert.That(() => map.RegisterTypes(agreeing)).ThrowsNothing();
        await Assert.That(() => map.RegisterTypes(missing)).Throws<ArgumentException>();
        await Assert.That(() => map.RegisterTypes(oneWay)).Throws<ArgumentException>();
    }

    [Test]
    public async Task ShouldRegisterNamelessRuleWithAttributedType() {
        var mapper = new TypeMapper();

        EventMap.Create(m => m.Read<Attributed, Deposited>(_ => Deposit)).RegisterTypes(mapper);

        await Assert.That(mapper.GetType("event-map.attributed")).IsEqualTo(typeof(Attributed));
    }

    [Test]
    public async Task ShouldAcceptNamelessRuleWithRegisteredType() {
        var mapper = new TypeMapper();
        mapper.AddType<Unmapped>("unmapped");
        mapper.AddType<Attributed>("renamed");

        EventMap.Create(m => {
                m.Read<Unmapped, Deposited>(_ => Deposit);
                m.Read<Attributed, Deposited>(_ => Deposit);
            }
        ).RegisterTypes(mapper);

        await Assert.That(mapper.GetTypeName<Unmapped>()).IsEqualTo("unmapped");
        await Assert.That(mapper.GetTypeName<Attributed>()).IsEqualTo("renamed");
    }

    [Test]
    public async Task ShouldRejectNamelessRuleWithUnknownType() {
        var map = EventMap.Create(m => m.Read<Unmapped, Deposited>(_ => Deposit));

        await Assert.That(() => map.RegisterTypes(new TypeMapper())).Throws<ArgumentException>();
    }

    [Test]
    public async Task ShouldRoundTripWithDefaultSerializer() {
        var mapper = new TypeMapper();
        Map.RegisterTypes(mapper);

        await VerifySerialization(new DefaultEventSerializer(new(JsonSerializerDefaults.Web), mapper));
    }

    [Test]
    public async Task ShouldRoundTripWithStaticSerializer() {
        var mapper = new TypeMapper();
        Map.RegisterTypes(mapper);

        await VerifySerialization(new DefaultStaticEventSerializer(EventMapJsonContext.Default, mapper));
    }

    static async Task VerifySerialization(IEventSerializer serializer) {
        var serialized = serializer.SerializeEvent(Map.ToStored(Deposit));

        await Assert.That(serialized.EventType).IsEqualTo("account.deposited.v2");

        var result = serializer.DeserializeEvent("{\"cents\":1250}"u8, "account.deposited.v1", "application/json");

        await Assert.That(Map.ToDomain(((SuccessfullyDeserialized)result).Payload)).IsEqualTo(Deposit);
    }

    record Unmapped;

    record DerivedDepositV2(decimal Amount) : DepositV2(Amount);

    record DerivedDeposited(Money Amount) : Deposited(Amount);

    class ReadOnlyMapper(Dictionary<Type, string> names, Dictionary<string, Type> types) : ITypeMapper {
        public bool TryGetTypeName(Type type, [NotNullWhen(true)] out string? typeName) => names.TryGetValue(type, out typeName);

        public bool TryGetType(string typeName, [NotNullWhen(true)] out Type? type) => types.TryGetValue(typeName, out type);
    }

    [JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
    [JsonSerializable(typeof(DepositV1))]
    [JsonSerializable(typeof(DepositV2))]
    partial class EventMapJsonContext : JsonSerializerContext;
}

[EventType("event-map.attributed")]
record Attributed;
