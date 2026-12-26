// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

// The analyzer doesn't know event maps yet, so it reports events named by a map as unregistered
#pragma warning disable EVTC001
#pragma warning disable CS0618 // Type or member is obsolete

using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;

namespace Eventuous.Tests;

public class AggregateStoreWithArchiveTests {
    static readonly StreamName         Stream  = new("Account-42");
    static readonly PersistenceCatalog Catalog = CreateCatalog();

    readonly InMemoryEventStore _hot     = new();
    readonly InMemoryEventStore _archive = new();

    [Test]
    [Arguments(null, false)]
    [Arguments(null, true)]
    [Arguments("retail", false)]
    [Arguments("retail", true)]
    public async Task ShouldUseBindingOfHotStore(string? key, bool bindArchive, CancellationToken cancellationToken) {
        // The old contract exists only in the archive
        await Seed(cancellationToken, new DepositV1(1250), new DepositV2(5));

        IEventReader archive = bindArchive ? ((IEventReader)_archive).WithPersistence(Catalog, key) : _archive;

        await AssertStoredAndLoaded(new(_hot.WithPersistence(Catalog, key), archive), new DepositV2(10), 17.5m, cancellationToken);
    }

    [Test]
    public async Task ShouldKeepRawEventsWithoutBinding(CancellationToken cancellationToken) {
        await Seed(cancellationToken, new Deposited(new(12.5m)), new Deposited(new(5)));

        await AssertStoredAndLoaded(new(_hot, _archive), new Deposited(new(10)), 17.5m, cancellationToken);
    }

    [Test]
    public async Task ShouldRejectAnotherBindingOfArchive() {
        var hot = _hot.WithPersistence(Catalog, "retail");

        await AssertRejected(((IEventReader)_archive).WithPersistence(Catalog), "the default store");
        await AssertRejected(((IEventReader)_archive).WithPersistence(CreateCatalog(), "retail"), "another persistence catalog");

        return;

        async Task AssertRejected(IEventReader archive, string expected) {
            var exception = await Assert.That(() => { _ = new AggregateStore<IEventReader>(hot, archive); }).Throws<PersistenceConfigurationException>();

            await Assert.That(exception!.Message).Contains(expected);
        }
    }

    async Task AssertStoredAndLoaded(AggregateStore<IEventReader> store, object stored, decimal balance, CancellationToken cancellationToken) {
        var account = await store.Load<BankAccount, AccountState>(Stream, cancellationToken);
        await Assert.That(account.State.Balance).IsEqualTo(new Money(balance));

        account.Deposit(10);
        await store.Store<BankAccount, AccountState>(Stream, account, cancellationToken);

        var last = await _hot.ReadEvents(Stream, new(2), 1, true, cancellationToken);
        await Assert.That(last[0].Payload).IsEqualTo(stored);

        var loaded      = await store.Load<BankAccount, AccountState>(Stream, cancellationToken);
        var loadedOrNew = await store.LoadOrNew<BankAccount, AccountState>(Stream, cancellationToken);

        await Assert.That(loaded.State.Balance).IsEqualTo(new Money(balance + 10));
        await Assert.That(loaded.OriginalVersion).IsEqualTo(2);
        await Assert.That(loadedOrNew.State.Balance).IsEqualTo(new Money(balance + 10));
    }

    async Task Seed(CancellationToken cancellationToken, object archived, object recent) {
        NewStreamEvent[] events = [new(Guid.NewGuid(), archived, new()), new(Guid.NewGuid(), recent, new())];

        await _archive.AppendEvents(Stream, ExpectedStreamVersion.NoStream, events[..1], cancellationToken);
        await _hot.AppendEvents(Stream, ExpectedStreamVersion.NoStream, events, cancellationToken);
        await _hot.TruncateStream(Stream, new(0), new(1), cancellationToken);
    }

    static PersistenceCatalog CreateCatalog()
        => PersistenceCatalog.Create(
            c => {
                c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>());
                c.Store("retail").Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>());
            },
            new TypeMapper()
        );

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }
}
