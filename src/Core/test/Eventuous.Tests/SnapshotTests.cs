// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.Tracing;
using System.Text.Json;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;
using Eventuous.Tests.Fixtures;
using Shouldly;

namespace Eventuous.Tests;

public class SnapshotTests {
    static readonly AccountId  Id     = new("42");
    static readonly StreamName Stream = new("Account-42");

    readonly RecordingStore _raw = new();

    // The mark

    [Test]
    public async Task ShouldRecognizeMark() {
        var id = Guid.NewGuid();

        await Assert.That(IsSnapshot(id.ToString("D"))).IsTrue();
        await Assert.That(IsSnapshot(id.ToString("D").ToUpperInvariant())).IsTrue();
        await Assert.That(IsSnapshot(JsonSerializer.SerializeToElement(id.ToString("D")))).IsTrue();

        await Assert.That(IsSnapshot(null)).IsFalse();
        await Assert.That(IsSnapshot("true")).IsFalse();
        await Assert.That(IsSnapshot(Guid.NewGuid().ToString("D"))).IsFalse();
        await Assert.That(SnapshotMark.IsSnapshot(new(id, new DayClosed(), new(), "application/json", 0))).IsFalse();

        return;

        bool IsSnapshot(object? mark)
            => SnapshotMark.IsSnapshot(new(id, new DayClosed(), new() { [MetaTags.Snapshot] = mark }, "application/json", 0));
    }

    [Test]
    public async Task ShouldCreateMarkedEvent() {
        var evt = SnapshotMark.CreateEvent(new BalanceV1(25));

        await Assert.That(evt.Payload).IsEqualTo(new BalanceV1(25));
        await Assert.That(evt.Metadata.GetString(MetaTags.Snapshot)).IsEqualTo(evt.Id.ToString("D"));
    }

    [Test]
    public async Task ShouldRemoveMarkFromCopy() {
        var marked = SnapshotMark.CreateEvent(new BalanceV1(25));
        marked.Metadata["tenant"] = "one";

        var clean = SnapshotMark.Remove(marked);

        await Assert.That(clean.Id).IsEqualTo(marked.Id);
        await Assert.That(clean.Metadata.ContainsKey(MetaTags.Snapshot)).IsFalse();
        await Assert.That(clean.Metadata.GetString("tenant")).IsEqualTo("one");
        await Assert.That(marked.Metadata.ContainsKey(MetaTags.Snapshot)).IsTrue();

        await Assert.That(SnapshotMark.Remove(clean).Metadata).IsSameReferenceAs(clean.Metadata);
    }

    // Loading without a rule

    [Test]
    public async Task ShouldSkipSnapshotsOfUndeclaredState(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Event(new Deposited(new(10))), Snapshot(new BalanceBroughtForward(new(100))), Event(new Deposited(new(5))));

        object[] expected = [new Deposited(new(10)), new Deposited(new(5))];

        foreach (var state in new[] {
                     await _raw.LoadState<AccountState>(Stream, cancellationToken: cancellationToken),
                     await _raw.LoadFullHistory<AccountState>(Stream, cancellationToken: cancellationToken),
                 }) {
            await Assert.That(state.State.Balance).IsEqualTo(new Money(15));
            await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(2));
            await Assert.That(state.Events.SequenceEqual(expected)).IsTrue();
        }

        var account = await _raw.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(account.State.Balance).IsEqualTo(new Money(15));
        await Assert.That(account.OriginalVersion).IsEqualTo(2);

#pragma warning disable CS0618 // Type or member is obsolete
        var legacy = await new StateStore(_raw, new DefaultEventSerializer(new(), new TypeMapper())).LoadState<AccountState>(Stream, cancellationToken);
#pragma warning restore CS0618 // Type or member is obsolete
        await Assert.That(legacy.Balance).IsEqualTo(new Money(15));
    }

    [Test]
    public async Task ShouldFoldUnmarkedSnapshotType(CancellationToken cancellationToken) {
        await Seed(cancellationToken, Event(new Deposited(new(10))), Event(new BalanceBroughtForward(new(100))), Event(new Deposited(new(5))));

        var state = await _raw.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(105));
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldKeepVersionWithOnlySnapshots(bool replayFrom, CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(state => {
                    if (replayFrom) state.ReplayFrom<PeriodOpened>();
                }
            )
        );
        await Seed(cancellationToken, Event(new DepositV2(10)), Snapshot(new BalanceV1(10)));
        await _raw.TruncateStream(Stream, new(1), ExpectedStreamVersion.Any, cancellationToken);

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(1));
        await Assert.That(state.Events).IsEmpty();
        await Assert.That(state.State.Balance).IsEqualTo(new Money(0));

        var account = await store.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(account.OriginalVersion).IsEqualTo(1);

        account.Deposit(5);
        await store.StoreAggregate<BankAccount, AccountState>(Stream, account, cancellationToken: cancellationToken);
    }

    // Loading with a rule

    [Test]
    public async Task ShouldLoadFromSnapshot(CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(AddSnapshot));
        await Seed(cancellationToken, Event(new DepositV2(10)), Event(new DepositV2(15)), Snapshot(new BalanceV1(25)), Event(new DepositV2(5)));

        object[] expected = [new BalanceBroughtForward(new(25)), new Deposited(new(5))];

        foreach (var state in new[] {
                     await store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken),
                     await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken),
                 }) {
            await Assert.That(state.State.Balance).IsEqualTo(new Money(30));
            await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(3));
            await Assert.That(state.Events.SequenceEqual(expected)).IsTrue();
        }

        foreach (var account in new[] {
                     await store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken),
                     await store.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken),
                 }) {
            await Assert.That(account.State.Balance).IsEqualTo(new Money(30));
            await Assert.That(account.OriginalVersion).IsEqualTo(3);
            await Assert.That(account.Original.SequenceEqual(expected)).IsTrue();
        }

        // Another state in the same stream
        var fraud = await store.LoadState<FraudDetectionState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(fraud.State.DepositCount).IsEqualTo(3);
        await Assert.That(fraud.StreamVersion).IsEqualTo(new ExpectedStreamVersion(3));
    }

    [Test]
    public async Task ShouldCountBusinessEventsSinceReplayPoint(CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(AddSnapshot));

        await Seed(
            cancellationToken,
            Event(new DepositV2(10)),
            Snapshot(new BalanceV1(10)),
            Event(new DepositV2(1)),
            Snapshot(new DayClosed()),
            Event(new DepositV2(2))
        );

        var target = StreamResolver.ForStream<AccountState>(null, store, null, Stream);

        await Assert.That((await TypedPersistence.Load(store, target, true, cancellationToken)).SinceReplayPoint).IsEqualTo(2);
        await Assert.That((await TypedPersistence.LoadAll(store, target, true, cancellationToken)).SinceReplayPoint).IsEqualTo(3);
    }

    [Test]
    public async Task ShouldNotUseUnmarkedEventAsReplayPoint(CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(AddSnapshot));
        await Seed(cancellationToken, Event(new DepositV2(10)), Event(new BalanceV1(25)), Event(new DepositV2(5)));

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(30));
        await Assert.That(state.Events.Length).IsEqualTo(3);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldSkipSnapshotsAfterRuleIsRemoved(bool replayFrom, CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(state => {
                    if (replayFrom) state.ReplayFrom<PeriodOpened>();
                }
            )
        );
        await Seed(cancellationToken, Event(new DepositV2(10)), Event(new DepositV2(15)), Snapshot(new BalanceV1(100)), Event(new DepositV2(5)));

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(30));
        await Assert.That(state.Events.Length).IsEqualTo(3);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldUseNewestReplayPoint(bool snapshotIsNewest, CancellationToken cancellationToken) {
        var store    = _raw.WithPersistence(CreateCatalog(state => AddSnapshot(state.ReplayFrom<PeriodOpened>())));
        var snapshot = Snapshot(new BalanceV1(10));
        var opened   = Event(new PeriodOpened(20));

        await Seed(cancellationToken, snapshotIsNewest ? [opened, snapshot] : [snapshot, opened]);

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(snapshotIsNewest ? 10 : 20));
        await Assert.That(state.Events.Length).IsEqualTo(1);
    }

    [Test]
    public async Task ShouldSkipPageOfSnapshots(CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(state => state.ReplayFrom<PeriodOpened>()));
        await Seed(cancellationToken, [Event(new PeriodOpened(25)), .. Enumerable.Range(0, 501).Select(_ => Snapshot(new BalanceV1(1)))]);

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(25));
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(501));
    }

    // Changed snapshots

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task ShouldSkipOrConvertOldContract(bool convert, CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(AddSnapshot, CreateMap(m => {
                        m.Map<BalanceBroughtForward, NewBalance>("account.balance.v2", e => new(e.Balance.Value), e => new(new(e.Total)));
                        if (convert) m.Read<BalanceV1, BalanceBroughtForward>("account.balance.v1", e => new(new(e.Amount)));
                        else m.Map<BalanceV1>("account.balance.v1");
                    }
                )
            )
        );
        await Seed(cancellationToken, Snapshot(new NewBalance(10)), Event(new DepositV2(5)), Snapshot(new BalanceV1(100)), Event(new DepositV2(1)));

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(convert ? 101 : 16));
    }

    [Test]
    public async Task ShouldSkipSnapshotStoredWithoutContract(CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(AddSnapshot));
        await Seed(cancellationToken, Event(new DepositV2(10)), Snapshot(new BalanceBroughtForward(new(100))));

        var state = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(10));
    }

    [Test]
    public async Task ShouldFoldUnmarkedOldContract(CancellationToken cancellationToken) {
        var map = CreateMap(m => m
            .Map<BalanceBroughtForward, NewBalance>("account.balance.v2", e => new(e.Balance.Value), e => new(new(e.Total)))
            .Map<BalanceV1>("account.balance.v1")
        );
        var store = _raw.WithPersistence(CreateCatalog<OldContractState>(
                state => state.Snapshot<BalanceBroughtForward>(s => new(s.Balance)).Every(100).InSameStream(),
                map
            )
        );
        await Seed(cancellationToken, Event(new BalanceV1(10)), Snapshot(new BalanceV1(100)), Event(new DepositV2(5)));

        var state = await store.LoadState<OldContractState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(15));
    }

    // Broken snapshots

    [Test]
    public async Task ShouldSkipSnapshotThatCannotBeConverted(CancellationToken cancellationToken) {
        var stream = new StreamName($"Account-{Guid.NewGuid():N}");
        var map    = CreateMap(m => m.Map<BalanceBroughtForward, BalanceV1>(
                "account.balance.v1",
                e => new(e.Balance.Value),
                e => e.Amount < 0 ? throw new FormatException("Negative") : new(new(e.Amount))
            )
        );
        var store = _raw.WithPersistence(CreateCatalog(AddSnapshot, map));

        using var log = new WarningLog(stream);

        NewStreamEvent[] events = [
            Event(new DepositV2(100)),
            Snapshot(new BalanceV1(25)),
            Event(new DepositV2(1)),
            Snapshot(new BalanceV1(-1)),
            Event(new DepositV2(2)),
            // Could not be deserialized
            Snapshot(new DayClosed()) with { Payload = null },
        ];
        await _raw.Inner.AppendEvents(stream, ExpectedStreamVersion.NoStream, events, cancellationToken);

        var state = await store.LoadState<AccountState>(stream, cancellationToken: cancellationToken);

        await Assert.That(state.State.Balance).IsEqualTo(new Money(28));
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(5));
        await Assert.That(log.Messages.Count).IsEqualTo(2);
        await Assert.That(log.Messages[0]).Contains("deserialized");
        await Assert.That(log.Messages[1]).Contains("Negative");
    }

    [Test]
    public async Task ShouldFailWhenStateRejectsSnapshot(CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(
            CreateCatalog<BrokenState>(state => state.Snapshot<BalanceBroughtForward>(_ => new(new(0))).Every(100).InSameStream())
        );
        await Seed(cancellationToken, Event(new DepositV2(10)), Snapshot(new BalanceV1(10)));

        await Assert.That(() => LoadBalance()!).Throws<NotSupportedException>();

        return;

        // The state is folded when it's used for the first time
        async Task<object> LoadBalance() => (await store.LoadState<BrokenState>(Stream, cancellationToken: cancellationToken)).State;
    }

    [Test]
    public async Task ShouldCompareSnapshotWithFullHistory(CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(AddSnapshot));

        await Seed(cancellationToken, Event(new DepositV2(10)), Snapshot(new BalanceV1(10)), Event(new DepositV2(5)));
        await store.EnsureSameReplay<AccountState>(Stream, cancellationToken: cancellationToken);

        await _raw.Inner.AppendEvents(Stream, ExpectedStreamVersion.Any, [Snapshot(new BalanceV1(14))], cancellationToken);
        await Assert.That(() => store.EnsureSameReplay<AccountState>(Stream, cancellationToken: cancellationToken)).Throws<ShouldAssertException>();
    }

    // Storing aggregates, command services have their own tests

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldStoreSnapshotOfAggregate(bool byId, CancellationToken cancellationToken) {
        var store = _raw.WithPersistence(CreateCatalog(AddFrequentSnapshot));
        await Seed(cancellationToken, Event(new DepositV2(10)), Event(new DepositV2(15)));

        var account = byId
            ? await store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken)
            : await store.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken);
        account.Deposit(5);

        var result = byId
            ? await store.StoreAggregate<BankAccount, AccountState, AccountId>(account, Id, cancellationToken: cancellationToken)
            : await store.StoreAggregate<BankAccount, AccountState>(Stream, account, cancellationToken: cancellationToken);

        await Assert.That(_raw.Writes).IsEqualTo(1);
        await Assert.That(result.NextExpectedVersion).IsEqualTo(3);
        await Assert.That(account.Changes.Count).IsEqualTo(1);
        await AssertStored(cancellationToken, true, new DepositV2(10), new DepositV2(15), new DepositV2(5), new BalanceV1(30));
    }

    [Test]
    public async Task ShouldStoreSnapshotOfNewAggregate(CancellationToken cancellationToken) {
        var store   = _raw.WithPersistence(CreateCatalog(AddFrequentSnapshot));
        var account = new BankAccount();
        for (var i = 0; i < 3; i++) account.Deposit(1);

        await store.StoreAggregate<BankAccount, AccountState>(Stream, account, cancellationToken: cancellationToken);

        await AssertStored(cancellationToken, true, new DepositV2(1), new DepositV2(1), new DepositV2(1), new BalanceV1(3));
    }

    [Test]
    [Arguments("loaded by user code")]
    [Arguments("loaded again by user code")]
    [Arguments("cleared")]
    [Arguments("added without applying")]
    [Arguments("failed to apply")]
    [Arguments("another stream")]
    [Arguments("another store")]
    [Arguments("unbound store")]
    public async Task ShouldNotStoreSnapshotOfUnknownState(string reason, CancellationToken cancellationToken) {
        var catalog = PersistenceCatalog.Create(
            c => {
                c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>(AddFrequentSnapshot));
                c.Store("other").Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>(AddFrequentSnapshot));
            },
            new TypeMapper()
        );
        var store = _raw.WithPersistence(catalog);
        await Seed(cancellationToken, Event(new DepositV2(10)), Event(new DepositV2(15)));

        var other = new InMemoryEventStore();

        foreach (var name in new[] { Stream, new("Account-1") }) {
            await other.AppendEvents(name, ExpectedStreamVersion.NoStream, [Event(new DepositV2(1)), Event(new DepositV2(1))], cancellationToken);
            if (name != Stream) await _raw.Inner.AppendEvents(name, ExpectedStreamVersion.NoStream, [Event(new DepositV2(1)), Event(new DepositV2(1))], cancellationToken);
        }

        var account = reason switch {
            "loaded by user code" => new(),
            "another stream"      => await Load(store, new("Account-1")),
            "another store"       => await Load(other.WithPersistence(catalog, "other"), Stream),
            "unbound store"       => await Load(other, Stream),
            _                     => await Load(store, Stream),
        };

        switch (reason) {
            case "loaded by user code" or "loaded again by user code":
                account.Load(1, [new Deposited(new(1))]);

                break;
            case "cleared":
                account.Deposit(100);
                account.ClearChanges();

                break;
            case "added without applying":
                account.AddOnly(new Deposited(new(1)));

                break;
            case "failed to apply":
                // The event is added, but it isn't in the state
                await Assert.That(() => account.Deposit(decimal.MaxValue)).Throws<OverflowException>();

                break;
        }

        account.Deposit(5);

        await store.StoreAggregate<BankAccount, AccountState>(Stream, account, cancellationToken: cancellationToken);

        var stored = await Read(cancellationToken);
        await Assert.That(stored.Length).IsEqualTo(2 + account.Changes.Count);
        await Assert.That(stored.Any(x => SnapshotMark.IsSnapshot(x))).IsFalse();

        return;

        Task<BankAccount> Load(IEventReader reader, StreamName stream) => reader.LoadAggregate<BankAccount, AccountState>(stream, cancellationToken: cancellationToken);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldRemoveCopiedMarkFromAggregate(bool declared, CancellationToken cancellationToken) {
        IEventStore store   = declared ? _raw.WithPersistence(CreateCatalog(AddFrequentSnapshot)) : _raw;
        var         copied  = Snapshot(new BalanceV1(1));
        var         account = new BankAccount();
        account.Deposit(5);

        await store.StoreAggregate<BankAccount, AccountState>(
            Stream,
            account,
            evt => evt with { Id = copied.Id, Metadata = copied.Metadata },
            cancellationToken
        );

        var loaded = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);
        await Assert.That(loaded.State.Balance).IsEqualTo(new Money(5));
    }

    [Test]
    public async Task ShouldRejectSnapshotContractFromAnotherState(CancellationToken cancellationToken) {
        // The map of the other state doesn't know the contract, so it would be stored as it is
        var catalog = PersistenceCatalog.Create(
            c => c.Store()
                .State<AccountState>(AccountEventMap.Create(), AddFrequentSnapshot)
                .State<DaysState>(EventMap.Create(m => m.Map<DayClosed>("account.day-closed.v1"))),
            new TypeMapper()
        );
        var days = new Days();
        days.Emit(new BalanceV1(1));

        var exception = await Assert.That(
                () => _raw.WithPersistence(catalog).StoreAggregate<Days, DaysState>(new("Days-1"), days, cancellationToken: cancellationToken)!
            )
            .Throws<InvalidOperationException>();

        await Assert.That(exception!.Message).Contains(nameof(BalanceV1));
        await Assert.That(_raw.Writes).IsEqualTo(0);
    }

    record DaysState : State<DaysState> {
        public DaysState() => On<DayClosed>((s, _) => s);
    }

    class Days : Aggregate<DaysState> {
        public void Emit(object evt) => Apply(evt);
    }

    static void AddFrequentSnapshot(StateBuilder<AccountState> state)
        => state.Snapshot<BalanceBroughtForward>(s => new(s.Balance)).Every(3).InSameStream();

    async Task<StreamEvent[]> Read(CancellationToken cancellationToken)
        => await _raw.Inner.ReadStream(Stream, StreamReadPosition.Start, cancellationToken: cancellationToken);

    async Task AssertStored(CancellationToken cancellationToken, bool withSnapshot, params object[] expected) {
        var events = await Read(cancellationToken);

        await Assert.That(events.Select(x => x.Payload!).SequenceEqual(expected)).IsTrue();
        await Assert.That(events[..^1].Any(x => SnapshotMark.IsSnapshot(x))).IsFalse();
        await Assert.That(SnapshotMark.IsSnapshot(events[^1])).IsEqualTo(withSnapshot);
    }

    static void AddSnapshot(StateBuilder<AccountState> state)
        => state.Snapshot<BalanceBroughtForward>(s => new(s.Balance)).Every(100).InSameStream();

    static EventMap CreateMap(Action<EventMapBuilder> configure)
        => EventMap.Create(m => {
                m.Map<Deposited, DepositV2>("account.deposited.v2", e => new(e.Amount.Value), e => new(new(e.Amount)));
                m.Map<PeriodOpened>("account.period-opened.v1");
                configure(m);
            }
        );

    static PersistenceCatalog CreateCatalog<TState>(Action<StateBuilder<TState>> configure, EventMap? map = null) where TState : State<TState>, new()
        => PersistenceCatalog.Create(c => c.Store().State(map ?? AccountEventMap.Create(), configure), new TypeMapper());

    record NewBalance(decimal Total);

    record OldContractState : State<OldContractState> {
        public Money Balance { get; private init; } = new(0);

        public OldContractState() {
            On<Deposited>((s, e) => s with { Balance = s.Balance + e.Amount });
            On<BalanceV1>((s, e) => s with { Balance = new(e.Amount) });
            On<BalanceBroughtForward>((s, e) => s with { Balance = e.Balance });
        }
    }

    record BrokenState : State<BrokenState> {
        public BrokenState() => On<BalanceBroughtForward>((_, _) => throw new NotSupportedException());
    }

    // Other tests can write to the same event source
    sealed class WarningLog(string stream) : EventListener {
        public List<string> Messages { get; } = [];

        protected override void OnEventSourceCreated(EventSource eventSource) {
            if (eventSource.Name == "eventuous.persistence") EnableEvents(eventSource, EventLevel.Warning);
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) {
            var message = string.Format(eventData.Message ?? "", [.. eventData.Payload ?? []]);
            if (stream != null && message.Contains(stream)) lock (Messages) Messages.Add(message);
        }
    }

    static PersistenceCatalog CreateCatalog(Action<StateBuilder<AccountState>> configure, EventMap? map = null)
        => PersistenceCatalog.Create(
            c => c.Store().Stream<AccountId>("Account", map ?? AccountEventMap.Create(), s => s.For(configure).For<FraudDetectionState>()),
            new TypeMapper()
        );

    static NewStreamEvent Event(object? payload) => new(Guid.NewGuid(), payload, new());

    static NewStreamEvent Snapshot(object payload) => SnapshotMark.CreateEvent(payload);

    // Bypasses the counters
    Task Seed(CancellationToken cancellationToken, params NewStreamEvent[] events)
        => _raw.Inner.AppendEvents(Stream, ExpectedStreamVersion.NoStream, events, cancellationToken);

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));

        public void AddOnly(object evt) => AddChange(evt);
    }
}
