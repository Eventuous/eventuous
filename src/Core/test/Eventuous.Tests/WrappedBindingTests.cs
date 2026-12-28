// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

#pragma warning disable CS0618 // Type or member is obsolete

using Eventuous.Diagnostics.Tracing;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;

namespace Eventuous.Tests;

public class WrappedBindingTests {
    const string Retail = "retail";

    static readonly AccountId          Id       = new("42");
    static readonly StreamName         Declared = new("Account-42");
    static readonly StreamName         Legacy   = new("BankAccount-42");
    static readonly PersistenceCatalog Catalog  = CreateCatalog();

    readonly InMemoryEventStore _hot     = new();
    readonly InMemoryEventStore _archive = new();

    public enum Wrapper { Tiered, TieredArchive, Traced, TracedTiered }

    [Test]
    [MatrixDataSource]
    public async Task ShouldRejectUnboundStoreWrapper([Matrix] Wrapper wrapper, CancellationToken cancellationToken) {
        await Append(_hot, Declared, new DepositV2(10), cancellationToken);
        var store = Wrap(wrapper);

        await AssertRejected(() => store.LoadState<AccountState>(Declared, cancellationToken: cancellationToken));
        await AssertRejected(() => store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken));
        await AssertRejected(() => store.LoadAggregate<BankAccount, AccountState>(Declared, cancellationToken: cancellationToken));
        await AssertRejected(
            () => store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, failIfNotFound: false, cancellationToken: cancellationToken)
        );
        await AssertRejected(() => store.StoreAggregate<BankAccount, AccountState>(Legacy, Deposit(5), cancellationToken: cancellationToken));
        await AssertRejected(() => store.StoreAggregate<BankAccount, AccountState, AccountId>(Deposit(5), Id, cancellationToken: cancellationToken));

        await Assert.That(await ReadPayloads(_hot, Declared, cancellationToken)).IsEquivalentTo(new object[] { new DepositV2(10) });
        await Assert.That(await _hot.StreamExists(Legacy, cancellationToken)).IsFalse();
    }

    [Test]
    public async Task ShouldRejectUnboundReaderAndWriterWrappers() {
        var bound = _hot.WithPersistence(Catalog);

        await AssertUnboundRejected(new TieredEventReader(bound, _archive), null);
        await AssertUnboundRejected(new TieredEventReader(_hot, bound), null);
        await AssertUnboundRejected(new TracedEventReader(bound), null);
        await AssertUnboundRejected(new TracedEventReader(new TieredEventReader(_hot, new TracedEventReader(bound))), null);
        await AssertUnboundRejected(null, new TracedEventWriter(bound));

        return;

        // The catalog that a command service already has doesn't change the outcome
        static async Task AssertUnboundRejected(IEventReader? reader, IEventWriter? writer) {
            foreach (var catalog in new[] { null, Catalog }) {
                await Assert.That(() => StreamResolver.GetCatalog(catalog, reader, writer))
                    .Throws<PersistenceConfigurationException>()
                    .WithMessageContaining("Bind the outermost wrapper using WithPersistence");
            }
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task ShouldKeepRawOperationsOfUnboundWrapper([Matrix] Wrapper wrapper, CancellationToken cancellationToken) {
        var store = Wrap(wrapper);

        await Append(store, Declared, new DepositV2(10), cancellationToken);

        await Assert.That(await ReadPayloads(store, Declared, cancellationToken)).IsEquivalentTo(new object[] { new DepositV2(10) });
    }

    [Test]
    [MatrixDataSource]
    public async Task ShouldUseBindingOfOuterWrapper([Matrix] Wrapper wrapper, [Matrix(null, Retail)] string? key, CancellationToken cancellationToken) {
        await Append(_hot, Declared, new DepositV2(10), cancellationToken);
        var store = Wrap(wrapper, key).WithPersistence(Catalog, key);

        var account = await store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken);
        account.Deposit(5);
        await store.StoreAggregate<BankAccount, AccountState, AccountId>(account, Id, cancellationToken: cancellationToken);

        var payloads = await ReadPayloads(_hot, Declared, cancellationToken);
        await Assert.That(payloads.SequenceEqual([new DepositV2(10), new DepositV2(5)])).IsTrue();
        await Assert.That(await _hot.StreamExists(Legacy, cancellationToken)).IsFalse();
        await Assert.That((await store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken)).State.Balance).IsEqualTo(new Money(15));
    }

    [Test]
    [MatrixDataSource]
    public async Task ShouldRejectAnotherBindingOfInnerEndpoint([Matrix] Wrapper wrapper) {
        await Assert.That(() => Wrap(wrapper).WithPersistence(Catalog, Retail))
            .Throws<PersistenceConfigurationException>()
            .WithMessageContaining("Cannot bind to store 'retail', an endpoint it wraps is already bound to the default store. Bind only the outermost wrapper");
        await Assert.That(() => Wrap(wrapper).WithPersistence(CreateCatalog()))
            .Throws<PersistenceConfigurationException>()
            .WithMessageContaining("of another persistence catalog");

        // The first inner endpoint has the right binding
        var tiers = new TieredEventReader(_hot.WithPersistence(Catalog), _archive.WithPersistence(Catalog, Retail));
        await Assert.That(() => tiers.WithPersistence(Catalog)).Throws<PersistenceConfigurationException>();
    }

    [Test]
    public async Task ShouldRejectAggregateStoreWithBoundArchiveOnly() {
        await AssertArchiveRejected(_archive.WithPersistence(Catalog));
        await AssertArchiveRejected(new TracedEventReader(_archive.WithPersistence(Catalog)));

        return;

        async Task AssertArchiveRejected(IEventReader archive)
            => await Assert.That(() => { _ = new AggregateStore<IEventReader>(_hot, archive); })
                .Throws<PersistenceConfigurationException>()
                .WithMessageContaining("Bind the hot store");
    }

    [Test]
    public async Task ShouldRejectAggregateStoreWithUnboundWrapper(CancellationToken cancellationToken) {
        IAggregateStore store = new AggregateStore<IEventReader>(Wrap(Wrapper.Traced), _archive);

        await AssertRejected(() => store.Store<BankAccount, AccountState>(Declared, Deposit(5), cancellationToken));
        await AssertRejected(() => store.LoadOrNew<BankAccount, AccountState>(Declared, cancellationToken));
        await AssertRejected(() => store.LoadOrNew<BankAccount, AccountState, AccountId>(Id, cancellationToken));
        await Assert.That(await _hot.StreamExists(Declared, cancellationToken)).IsFalse();
    }

    IEventStore Wrap(Wrapper wrapper, string? key = null)
        => wrapper switch {
            Wrapper.Tiered        => new TieredEventStore(_hot.WithPersistence(Catalog, key), _archive),
            Wrapper.TieredArchive => new TieredEventStore(_hot, _archive.WithPersistence(Catalog, key)),
            Wrapper.Traced        => new TracedEventStore(_hot.WithPersistence(Catalog, key)),
            Wrapper.TracedTiered  => new TracedEventStore(new TieredEventStore(_hot.WithPersistence(Catalog, key), _archive)),
            _                     => throw new ArgumentOutOfRangeException(nameof(wrapper), wrapper, null),
        };

    static async Task AssertRejected(Func<Task> action)
        => await Assert.That(action)
            .Throws<PersistenceConfigurationException>()
            .WithMessageContaining("Bind the outermost wrapper using WithPersistence");

    static Task Append(IEventWriter writer, StreamName stream, object payload, CancellationToken cancellationToken)
        => writer.AppendEvents(stream, ExpectedStreamVersion.NoStream, [new NewStreamEvent(Guid.NewGuid(), payload, new())], cancellationToken);

    static async Task<object[]> ReadPayloads(IEventReader reader, StreamName stream, CancellationToken cancellationToken)
        => [.. (await reader.ReadStream(stream, StreamReadPosition.Start, cancellationToken: cancellationToken)).Select(x => x.Payload!)];

    static BankAccount Deposit(decimal amount) {
        var account = new BankAccount();
        account.Deposit(amount);

        return account;
    }

    static PersistenceCatalog CreateCatalog()
        => PersistenceCatalog.Create(
            c => {
                c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>());
                c.Store(Retail).Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>());
            },
            new TypeMapper()
        );

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }
}
