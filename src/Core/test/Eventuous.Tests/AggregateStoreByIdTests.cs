// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

#pragma warning disable CS0618 // Type or member is obsolete

using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;

namespace Eventuous.Tests;

public class AggregateStoreByIdTests {
    static readonly AccountId  Id       = new("42");
    static readonly StreamName Declared = new("Account-42");
    static readonly StreamName Legacy   = new("BankAccount-42");
    static readonly StreamName Mapped   = new("Mapped-42");

    static readonly PersistenceCatalog Catalog = PersistenceCatalog.Create(
        c => c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>()),
        new TypeMapper()
    );

    readonly InMemoryEventStore _raw     = new();
    readonly InMemoryEventStore _archive = new();

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldUseDeclaredStreamById(bool withArchive, CancellationToken cancellationToken) {
        var store = CreateStore(_raw.WithPersistence(Catalog), withArchive);

        await store.Store<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken);

        await AssertStored(Declared, new DepositV2(10), cancellationToken);
        await Assert.That(await _raw.StreamExists(Legacy, cancellationToken)).IsFalse();

        // Loading a stream with another name would return a new aggregate
        await SeedLegacy(cancellationToken);
        await AssertLoaded(store.Load<BankAccount, AccountState, AccountId>(Id, cancellationToken), 10);
        await AssertLoaded(store.LoadOrNew<BankAccount, AccountState, AccountId>(Id, cancellationToken), 10);
        await AssertLoaded(store.Load<BankAccount, AccountState, AccountId>(new StreamNameMap(), Id, cancellationToken), 10);
        await AssertLoaded(store.LoadOrNew<BankAccount, AccountState, AccountId>(new StreamNameMap(), Id, cancellationToken), 10);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldRejectMapForDeclaredId(bool withArchive, CancellationToken cancellationToken) {
        var store = CreateStore(_raw.WithPersistence(Catalog), withArchive);

        await AssertRejected(() => store.Load<BankAccount, AccountState, AccountId>(CreateMap(), Id, cancellationToken));
        await AssertRejected(() => store.LoadOrNew<BankAccount, AccountState, AccountId>(CreateMap(), Id, cancellationToken));

        return;

        static async Task AssertRejected(Func<Task> action)
            => await Assert.That(action).Throws<PersistenceConfigurationException>().WithMessageContaining(nameof(StreamNameMap));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldRejectUnboundWriterWithBoundReader(bool withArchive, CancellationToken cancellationToken) {
        IEventReader    reader = withArchive ? new TieredEventReader(_raw, _archive) : _raw;
        IAggregateStore store  = new AggregateStore(reader.WithPersistence(Catalog), _raw);

        await Assert.That(async () => await store.Store<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken))
            .Throws<PersistenceConfigurationException>()
            .WithMessageContaining("writer InMemoryEventStore is not bound");
        await Assert.That(await _raw.StreamExists(Legacy, cancellationToken)).IsFalse();
        await Assert.That(await _raw.StreamExists(Declared, cancellationToken)).IsFalse();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldRejectUnboundEndpointForStreamName(bool boundReader, CancellationToken cancellationToken) {
        var             bound  = _raw.WithPersistence(Catalog);
        IAggregateStore store  = boundReader ? new AggregateStore(bound, _raw) : new AggregateStore(_raw, bound);
        var             reason = $"{(boundReader ? "writer" : "reader")} InMemoryEventStore is not bound";

        await AssertRejected(() => store.Store<BankAccount, AccountState>(Declared, Deposit(10), cancellationToken));
        await AssertRejected(() => store.Load<BankAccount, AccountState>(Declared, cancellationToken));
        await AssertRejected(() => store.LoadOrNew<BankAccount, AccountState>(Declared, cancellationToken));
        await Assert.That(await _raw.StreamExists(Declared, cancellationToken)).IsFalse();

        return;

        // The operation can fail before it returns a task
        async Task AssertRejected(Func<Task> action)
            => await Assert.That(async () => await action()).Throws<PersistenceConfigurationException>().WithMessageContaining(reason);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldKeepLegacyNamesWithoutDeclarations(bool withArchive, CancellationToken cancellationToken) {
        var store = CreateStore(_raw, withArchive);

        await store.Store<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken);
        await store.Store<BankAccount, AccountState>(Mapped, Deposit(5), cancellationToken);

        await AssertStored(Legacy, new Deposited(new(10)), cancellationToken);
        await AssertLoaded(store.Load<BankAccount, AccountState, AccountId>(Id, cancellationToken), 10);
        await AssertLoaded(store.LoadOrNew<BankAccount, AccountState, AccountId>(Id, cancellationToken), 10);
        await AssertLoaded(store.Load<BankAccount, AccountState, AccountId>(new StreamNameMap(), Id, cancellationToken), 10);
        await AssertLoaded(store.Load<BankAccount, AccountState, AccountId>(CreateMap(), Id, cancellationToken), 5);
        await AssertLoaded(store.LoadOrNew<BankAccount, AccountState, AccountId>(CreateMap(), Id, cancellationToken), 5);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldNotCompareIdWithState(bool withArchive, CancellationToken cancellationToken) {
        var store = CreateStore(_raw, withArchive);

        var other = await _raw.LoadAggregate<OtherAccount, OtherState, AccountId>(
            new("another"),
            failIfNotFound: false,
            cancellationToken: cancellationToken
        );
        other.Deposit(100);

        await store.Store<OtherAccount, OtherState, AccountId>(other, Id, cancellationToken);

        await AssertStored(new("OtherAccount-42"), new Deposited(new(100)), cancellationToken);
    }

    [Test]
    public async Task ShouldKeepNamesOfCustomStore(CancellationToken cancellationToken) {
        var             custom = new CustomStore();
        IAggregateStore store  = custom;

        await store.Store<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken);
        await store.Load<BankAccount, AccountState, AccountId>(Id, cancellationToken);
        await store.LoadOrNew<BankAccount, AccountState, AccountId>(Id, cancellationToken);
        await store.Load<BankAccount, AccountState, AccountId>(CreateMap(), Id, cancellationToken);
        await store.LoadOrNew<BankAccount, AccountState, AccountId>(CreateMap(), Id, cancellationToken);

        await Assert.That(custom.Streams.SequenceEqual([Legacy, Legacy, Legacy, Mapped, Mapped])).IsTrue();
    }

    IAggregateStore CreateStore(IEventStore store, bool withArchive)
        => withArchive ? new AggregateStore<IEventReader>(store, _archive) : new AggregateStore(store, store);

    static StreamNameMap CreateMap() {
        var map = new StreamNameMap();
        map.Register<AccountId>(id => new($"Mapped-{id.Value}"));

        return map;
    }

    Task SeedLegacy(CancellationToken cancellationToken)
        => _raw.AppendEvents(
            Legacy,
            ExpectedStreamVersion.NoStream,
            [new NewStreamEvent(Guid.NewGuid(), new DepositV2(1000), new())],
            cancellationToken
        );

    async Task AssertStored(StreamName stream, object expected, CancellationToken cancellationToken) {
        var events = await _raw.ReadStream(stream, StreamReadPosition.Start, cancellationToken: cancellationToken);

        await Assert.That(events.Length).IsEqualTo(1);
        await Assert.That(events[0].Payload).IsEqualTo(expected);
    }

    static async Task AssertLoaded(Task<BankAccount> load, decimal balance)
        => await Assert.That((await load).State.Balance).IsEqualTo(new Money(balance));

    static BankAccount Deposit(decimal amount) {
        var account = new BankAccount();
        account.Deposit(amount);

        return account;
    }

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }

    record OtherState : State<OtherState, AccountId>;

    class OtherAccount : Aggregate<OtherState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }

    class CustomStore : IAggregateStore {
        public List<StreamName> Streams { get; } = [];

        public Task<AppendEventsResult> Store<TAggregate, TState>(StreamName streamName, TAggregate aggregate, CancellationToken cancellationToken)
            where TAggregate : Aggregate<TState> where TState : State<TState>, new() {
            Streams.Add(streamName);

            return Task.FromResult(AppendEventsResult.NoOp);
        }

        public Task<TAggregate> Load<TAggregate, TState>(StreamName streamName, CancellationToken cancellationToken)
            where TAggregate : Aggregate<TState> where TState : State<TState>, new() {
            Streams.Add(streamName);

            return Task.FromResult(Activator.CreateInstance<TAggregate>());
        }

        public Task<TAggregate> LoadOrNew<TAggregate, TState>(StreamName streamName, CancellationToken cancellationToken)
            where TAggregate : Aggregate<TState> where TState : State<TState>, new()
            => Load<TAggregate, TState>(streamName, cancellationToken);
    }
}
