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
}
