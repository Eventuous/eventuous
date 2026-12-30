// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;
using Eventuous.Tests.Fixtures;
using Shouldly;

namespace Eventuous.Tests;

public class ReplayFromTests {
    static readonly AccountId  Id     = new("42");
    static readonly StreamName Stream = new("Account-42");

    static readonly PersistenceCatalog Catalog = PersistenceCatalog.Create(
        c => c.Store().Stream<AccountId>(
            "Account",
            AccountEventMap.Create(),
            s => s.For<AccountState>(state => state.ReplayFrom<PeriodOpened>()).For<FraudDetectionState>()
        ),
        new TypeMapper()
    );

    // The deposits before the replay point add up to its amount
    static readonly object[] Account = [new DepositV2(10), new DepositV2(15), new PeriodOpened(25), new DepositV2(5)];

    readonly RecordingStore _raw = new();
    readonly IEventStore    _store;

    public ReplayFromTests() => _store = _raw.WithPersistence(Catalog);

    [Test]
    public async Task ShouldLoadFromReplayPoint(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);

        object[] expected = [new PeriodOpened(25), new Deposited(new(5))];

        foreach (var state in new[] {
                     await _store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken),
                     await _store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken),
                 }) {
            await Assert.That(state.State.Balance).IsEqualTo(new Money(30));
            await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(3));
            await Assert.That(state.Events.SequenceEqual(expected)).IsTrue();
        }

        foreach (var account in new[] {
                     await _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken),
                     await _store.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken),
                 }) {
            await Assert.That(account.State.Balance).IsEqualTo(new Money(30));
            await Assert.That(account.OriginalVersion).IsEqualTo(3);
            await Assert.That(account.Original.SequenceEqual(expected)).IsTrue();
        }
    }

    [Test]
    public async Task ShouldReplayEverythingForOtherState(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);

        var fraud = await _store.LoadState<FraudDetectionState, AccountId>(Id, cancellationToken: cancellationToken);

        await Assert.That(fraud.State.DepositCount).IsEqualTo(3);
        await Assert.That(fraud.StreamVersion).IsEqualTo(new ExpectedStreamVersion(3));
    }

    [Test]
    public async Task ShouldUseNewestReplayPoint(CancellationToken cancellationToken) {
        await Seed(cancellationToken, [.. Account, new PeriodOpened(30), new DepositV2(1)]);

        var state = await Load(_store, cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(31));
        await Assert.That(state.Events.SequenceEqual([new PeriodOpened(30), new Deposited(new(1))])).IsTrue();
    }

    [Test]
    [Arguments(0, 1)]
    [Arguments(499, 1)]
    [Arguments(500, 2)]
    [Arguments(999, 2)]
    [Arguments(1000, 3)]
    public async Task ShouldFindReplayPointAroundPageBoundary(int deposits, int expectedReads, CancellationToken cancellationToken) {
        await Seed(cancellationToken, [new DepositV2(100), new PeriodOpened(25), .. Enumerable.Repeat(new DepositV2(1), deposits)]);

        var state = await Load(_store, cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(25 + deposits));
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(deposits + 1));
        await Assert.That(state.Events.Length).IsEqualTo(deposits + 1);
        await Assert.That(_raw.Reads).IsEqualTo(expectedReads);
    }

    [Test]
    [Arguments(1)]
    [Arguments(500)]
    [Arguments(501)]
    public async Task ShouldReplayEverythingWithoutReplayPoint(int deposits, CancellationToken cancellationToken) {
        await Seed(cancellationToken, [.. Enumerable.Range(1, deposits).Select(x => new DepositV2(x))]);

        var state = await Load(_store, cancellationToken);

        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(deposits - 1));
        await Assert.That(state.Events.SequenceEqual(Enumerable.Range(1, deposits).Select(x => new Deposited(new(x))))).IsTrue();
    }

    [Test]
    public async Task ShouldLoadWhenReplayPointIsOnlyEvent(CancellationToken cancellationToken) {
        await Seed(cancellationToken, new PeriodOpened(25));

        var state = await Load(_store, cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(25));
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(0));
    }

    [Test]
    public async Task ShouldNotConvertEventsBeforeReplayPoint(CancellationToken cancellationToken) {
        await Seed(cancellationToken, null, new PeriodOpened(25), new DepositV2(5));

        var state = await Load(_store, cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(30));
    }

    [Test]
    public async Task ShouldRejectUndecodableEventAfterReplayPoint(CancellationToken cancellationToken) {
        await Seed(cancellationToken, new PeriodOpened(25), null, new DepositV2(5));

        var exception = await Assert.That(() => Load(_store, cancellationToken)!).Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains("revision 1");
    }

    [Test]
    public async Task ShouldLoadTruncatedStream(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);
        await _raw.TruncateStream(Stream, new(3), ExpectedStreamVersion.Any, cancellationToken);

        var state = await Load(_store, cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(5));
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(3));
    }

    [Test]
    public async Task ShouldFailWhenStreamDisappears(CancellationToken cancellationToken) {
        await Seed(cancellationToken, [.. Enumerable.Repeat(new DepositV2(1), 501)]);
        var reader = new BackwardsReader((start, count, ct) => start == StreamReadPosition.End
            ? _raw.ReadEventsBackwards(Stream, start, count, ct)
            : _raw.ReadEventsBackwards(new("Missing-42"), start, count, ct)
        ).WithPersistence(Catalog);

        // A missing stream is allowed, but this one has events
        await Assert.That(() => Load(reader, cancellationToken, false)!).Throws<InvalidOperationException>();
        await Assert.That(() => reader.LoadAggregate<BankAccount, AccountState, AccountId>(Id, failIfNotFound: false, cancellationToken: cancellationToken)!)
            .Throws<InvalidOperationException>();
    }

    [Test]
    [Timeout(30_000)]
    public async Task ShouldFailWhenReaderRepeatsPage(CancellationToken cancellationToken) {
        await Seed(cancellationToken, [.. Enumerable.Repeat(new DepositV2(1), 501)]);
        var reader = new BackwardsReader((_, count, ct) => _raw.ReadEventsBackwards(Stream, StreamReadPosition.End, count, ct)).WithPersistence(Catalog);

        await Assert.That(() => Load(reader, cancellationToken)!).Throws<InvalidOperationException>();
    }

    [Test]
    public async Task ShouldHandleMissingStream(CancellationToken cancellationToken) {
        var state   = await Load(_store, cancellationToken, false);
        var account = await _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, failIfNotFound: false, cancellationToken: cancellationToken);

        await Assert.That(state.StreamVersion).IsEqualTo(ExpectedStreamVersion.NoStream);
        await Assert.That(state.Events).IsEmpty();
        await Assert.That(account.OriginalVersion).IsEqualTo(-1);

        await Assert.That(() => Load(_store, cancellationToken)!).Throws<StreamNotFound>();
        await Assert.That(() => _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken)!)
            .Throws<AggregateNotFoundException<BankAccount, AccountState>>();
    }

    [Test]
    public async Task ShouldNotNeedArchive(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);
        await _raw.TruncateStream(Stream, new(2), ExpectedStreamVersion.Any, cancellationToken);
        var archive = new BackwardsReader((_, _, _) => throw new IOException("Archive unavailable"));
        var store   = new TieredEventStore(_raw, archive).WithPersistence(Catalog);

        var state = await Load(store, cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(30));
    }

    // Full history

    [Test]
    public async Task ShouldLoadFullHistory(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);
        var store = _raw.WithPersistence(CreateCatalog<TotalsState>());

        object[] expected = [new Deposited(new(10)), new Deposited(new(15)), new PeriodOpened(25), new Deposited(new(5))];

        var byId   = await store.LoadFullHistory<TotalsState, AccountId>(Id, cancellationToken: cancellationToken);
        var byName = await store.LoadFullHistory<TotalsState>(Stream, cancellationToken: cancellationToken);

        foreach (var state in new[] { byId, byName }) {
            await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(3));
            await Assert.That(state.Events.SequenceEqual(expected)).IsTrue();
        }

        await Assert.That(byId.State.Id).IsEqualTo(Id);
    }

    [Test]
    public async Task ShouldLoadFullHistoryWithoutDeclarations(CancellationToken cancellationToken) {
        await _raw.Inner.AppendEvents(
            Stream,
            ExpectedStreamVersion.NoStream,
            [new(Guid.NewGuid(), new Deposited(new(10)), new()), new(Guid.NewGuid(), new PeriodOpened(25), new())],
            cancellationToken
        );

        var state = await _raw.LoadFullHistory<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(25));
        await Assert.That(state.Events.Length).IsEqualTo(2);
    }

    [Test]
    public async Task ShouldHandleMissingStreamInFullHistory(CancellationToken cancellationToken) {
        var state = await _store.LoadFullHistory<AccountState>(Stream, false, cancellationToken);

        await Assert.That(state.StreamVersion).IsEqualTo(ExpectedStreamVersion.NoStream);
        await Assert.That(() => _store.LoadFullHistory<AccountState>(Stream, cancellationToken: cancellationToken)!).Throws<StreamNotFound>();
    }

    [Test]
    public async Task ShouldAcceptSameReplay(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);

        await _store.EnsureSameReplay<AccountState>(Stream, cancellationToken: cancellationToken);
    }

    [Test]
    public async Task ShouldReportDifferentReplay(CancellationToken cancellationToken) {
        await Seed(cancellationToken, new DepositV2(10), new DepositV2(15), new PeriodOpened(20), new DepositV2(5));
        var store = _raw.WithPersistence(CreateCatalog<TotalsState>());

        // From the replay point it's 25, and 50 from the full history
        await Assert.That(() => store.EnsureSameReplay<TotalsState>(Stream, cancellationToken: cancellationToken)).Throws<ShouldAssertException>();
    }

    [Test]
    public async Task ShouldReportReplayWithoutReplayPoint(CancellationToken cancellationToken) {
        await Seed(cancellationToken, new DepositV2(10), new DepositV2(15));

        var exception = await Assert.That(() => _store.EnsureSameReplay<AccountState>(Stream, cancellationToken: cancellationToken))
            .Throws<ShouldAssertException>();

        await Assert.That(exception!.Message).Contains("replay point");
    }

    [Test]
    public async Task ShouldUseCustomComparison(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);
        var store = _raw.WithPersistence(CreateCatalog<TotalsState>());

        (Money Full, Money Replayed) balances = default;

        await store.EnsureSameReplay<TotalsState>(Stream, (full, replayed) => balances = (full.Balance, replayed.Balance), cancellationToken);

        await Assert.That(balances).IsEqualTo((new Money(55), new Money(30)));
    }

    [Test]
    public async Task ShouldComparePrivateMembersOnlyWithCustomComparison(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Account);
        var store = _raw.WithPersistence(CreateCatalog<HiddenState>());

        await store.EnsureSameReplay<HiddenState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(() => store.EnsureSameReplay<HiddenState>(Stream, (full, replayed) => replayed.ShouldBe(full), cancellationToken))
            .Throws<ShouldAssertException>();
    }

    static PersistenceCatalog CreateCatalog<TState>() where TState : State<TState>, new()
        => PersistenceCatalog.Create(
            c => c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<TState>(state => state.ReplayFrom<PeriodOpened>())),
            new TypeMapper()
        );

    static Task<FoldedEventStream<AccountState>> Load(IEventReader reader, CancellationToken cancellationToken, bool failIfNotFound = true)
        => reader.LoadState<AccountState, AccountId>(Id, failIfNotFound, cancellationToken);

    // Bypasses the counters
    Task Seed(CancellationToken cancellationToken, params object?[] payloads)
        => _raw.Inner.AppendEvents(
            Stream,
            ExpectedStreamVersion.NoStream,
            [.. payloads.Select(x => new NewStreamEvent(Guid.NewGuid(), x, new()))],
            cancellationToken
        );

    class BankAccount : Aggregate<AccountState>;

    // Cannot be replayed from the opening, as it adds the amount instead of replacing the state
    record TotalsState : State<TotalsState, AccountId> {
        public Money Balance { get; private init; } = new(0);

        public TotalsState() {
            On<Deposited>((s, e) => s with { Balance = s.Balance + e.Amount });
            On<PeriodOpened>((s, e) => s with { Balance = s.Balance + new Money(e.OpeningAmount) });
        }
    }

    record HiddenState : State<HiddenState> {
        int _deposits;

        public HiddenState() {
            On<Deposited>((s, _) => s with { _deposits = s._deposits + 1 });
            On<PeriodOpened>((s, _) => s);
        }
    }

    class BackwardsReader(Func<StreamReadPosition, int, CancellationToken, IAsyncEnumerable<StreamEvent>> read) : IEventReader {
        public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken)
            => throw new NotSupportedException();

        public async IAsyncEnumerable<StreamEvent> ReadEventsBackwards(
                StreamName                                 stream,
                StreamReadPosition                         start,
                int                                        count,
                [EnumeratorCancellation] CancellationToken cancellationToken
            ) {
            await foreach (var evt in read(start, count, cancellationToken)) yield return evt;
        }
    }
}
