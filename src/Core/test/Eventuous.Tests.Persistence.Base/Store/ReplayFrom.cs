using Eventuous.Sut.Domain.Accounts;
using Eventuous.Tests.Persistence.Base.Fixtures;

namespace Eventuous.Tests.Persistence.Base.Store;

public abstract class StoreReplayTests<T>(T fixture) where T : StoreFixtureBase {
    [Test]
    [Category("Store")]
    public async Task ShouldLoadFromReplayPoint(CancellationToken cancellationToken) {
        var catalog = PersistenceCatalog.Create(
            c => c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>(state => state.ReplayFrom<PeriodOpened>())),
            fixture.TypeMapper
        );
        var store = fixture.EventStore.WithPersistence(catalog);
        var id    = new AccountId(Guid.NewGuid().ToString("N"));

        object[] events = [.. Enumerable.Repeat(new DepositV2(1), 501), new PeriodOpened(25), new DepositV2(5)];

        await fixture.EventStore.AppendEvents(
            new($"Account-{id}"),
            ExpectedStreamVersion.NoStream,
            [.. events.Select(x => new NewStreamEvent(Guid.NewGuid(), x, new()))],
            cancellationToken
        );

        var state = await store.LoadState<AccountState, AccountId>(id, cancellationToken: cancellationToken);
        var full  = await store.LoadFullHistory<AccountState, AccountId>(id, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(30));
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(502));
        await Assert.That(state.Events.SequenceEqual([new PeriodOpened(25), new Deposited(new(5))])).IsTrue();
        await Assert.That(full.Events.Length).IsEqualTo(503);
        await Assert.That(full.StreamVersion).IsEqualTo(state.StreamVersion);
        await Assert.That(full.State.Balance).IsEqualTo(state.State.Balance);
    }

    [Test]
    [Category("Store")]
    public async Task ShouldLoadFromStoredSnapshot(CancellationToken cancellationToken) {
        const int deposits = 600;

        var (store, id, stream) = CreateStore();

        var account = new BankAccount();
        for (var i = 0; i < deposits; i++) account.Deposit(1);

        var result = await store.StoreAggregate<BankAccount, AccountState>(stream, account, cancellationToken: cancellationToken);
        await Assert.That(result.NextExpectedVersion).IsEqualTo(deposits);

        // The snapshot must be the last event of the batch
        var stored = await fixture.EventStore.ReadStream(stream, StreamReadPosition.Start, cancellationToken: cancellationToken);
        await Assert.That(stored.Length).IsEqualTo(deposits + 1);
        await Assert.That(stored[^1].Payload).IsEqualTo(new BalanceV1(deposits));
        await Assert.That(stored[^1].Revision).IsEqualTo(deposits);
        await Assert.That(stored[^1].Metadata.GetString(MetaTags.Snapshot)).IsEqualTo(stored[^1].Id.ToString("D"));

        var state = await store.LoadState<AccountState, AccountId>(id, cancellationToken: cancellationToken);
        var full  = await store.LoadFullHistory<AccountState, AccountId>(id, cancellationToken: cancellationToken);
        var fraud = await store.LoadState<FraudDetectionState, AccountId>(id, cancellationToken: cancellationToken);

        await Assert.That(state.Events.SequenceEqual([new BalanceBroughtForward(new(deposits))])).IsTrue();
        await Assert.That(full.Events.Length).IsEqualTo(deposits);
        await Assert.That(full.State.Balance).IsEqualTo(state.State.Balance);
        await Assert.That(fraud.State.DepositCount).IsEqualTo(deposits);

        foreach (var version in new[] { state.StreamVersion, full.StreamVersion, fraud.StreamVersion }) {
            await Assert.That(version).IsEqualTo(new ExpectedStreamVersion(deposits));
        }
    }

    [Test]
    [Category("Store")]
    public async Task ShouldNotUseCopiedMark(CancellationToken cancellationToken) {
        var (store, id, stream) = CreateStore();

        var snapshotId = Guid.NewGuid();
        var metadata   = new Metadata { [MetaTags.Snapshot] = snapshotId.ToString("D") };

        await fixture.EventStore.AppendEvents(
            stream,
            ExpectedStreamVersion.NoStream,
            [new(Guid.NewGuid(), new DepositV2(10), new()), new(snapshotId, new BalanceV1(20), metadata), new(Guid.NewGuid(), new DepositV2(5), new(metadata))],
            cancellationToken
        );

        var state = await store.LoadState<AccountState, AccountId>(id, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(25));
    }

    (IEventStore Store, AccountId Id, StreamName Stream) CreateStore() {
        var id = new AccountId(Guid.NewGuid().ToString("N"));

        return (fixture.EventStore.WithPersistence(SnapshotCatalog.Create(fixture.TypeMapper)), id, new($"Account-{id}"));
    }

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }
}

static class SnapshotCatalog {
    public static PersistenceCatalog Create(ITypeMapper typeMapper)
        => PersistenceCatalog.Create(
            c => c.Store()
                .Stream<AccountId>(
                    "Account",
                    AccountEventMap.Create(),
                    s => s.For<AccountState>(state => state.Snapshot<BalanceBroughtForward>(x => new(x.Balance)).Every(500).InSameStream())
                        .For<FraudDetectionState>()
                ),
            typeMapper
        );
}
