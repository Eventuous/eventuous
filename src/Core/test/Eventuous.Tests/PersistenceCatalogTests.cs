// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sut.Domain.Accounts;

namespace Eventuous.Tests;

public class PersistenceCatalogTests {
    static readonly EventMap Map = AccountEventMap.Create();

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("Bank-Account")]
    public async Task ShouldRejectInvalidPrefix(string prefix)
        => await AssertRejected(c => c.Store().Stream<AccountId>(prefix, Map, s => s.For<AccountState>()));

    [Test]
    [Arguments("")]
    [Arguments(" ")]
    public async Task ShouldRejectBlankKey(string key) => await AssertRejected(c => c.Store(key));

    [Test]
    public async Task ShouldRejectSecondStreamForId() {
        var exception = await AssertRejected(c => c.Store()
            .Stream<AccountId>("Account", Map, s => s.For<AccountState>())
            .Stream<AccountId>(id => new($"accounts/{id.Value}"), Map, s => s.For<FraudDetectionState>())
        );

        await Assert.That(exception.Message).Contains(nameof(AccountId));
    }

    [Test]
    public async Task ShouldRejectSecondStreamForIdAcrossStoreCalls()
        => await AssertRejected(c => {
                c.Store("retail").Stream<AccountId>("Account", Map, s => s.For<AccountState>());
                c.Store("retail").Stream<AccountId>("Ledger", Map, s => s.For<FraudDetectionState>());
            }
        );

    [Test]
    public async Task ShouldRejectSecondProfileInStream()
        => await AssertRejected(c => c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>().For<AccountState>()));

    [Test]
    public async Task ShouldRejectSecondProfileInAnotherStream()
        => await AssertRejected(c => c.Store()
            .Stream<AccountId>("Account", Map, s => s.For<AccountState>())
            .Stream<OtherId>("Other", Map, s => s.For<AccountState>())
        );

    [Test]
    public async Task ShouldRejectSecondProfileFromState() {
        await AssertRejected(c => c.Store().State<AccountState>(Map).State<AccountState>(Map));
        await AssertRejected(c => c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>()).State<AccountState>(Map));
        await AssertRejected(c => c.Store().State<AccountState>(Map).Stream<AccountId>("Account", Map, s => s.For<AccountState>()));
    }

    [Test]
    public async Task ShouldRejectStateWithAnotherId() {
        await AssertMismatch<OtherIdState>();
        await AssertMismatch<DerivedOtherIdState>();

        return;

        static async Task AssertMismatch<TState>() where TState : State<TState>, new() {
            var exception = await AssertRejected(c => c.Store().Stream<AccountId>("Account", Map, s => s.For<TState>()));

            await Assert.That(exception.Message).Contains(typeof(TState).Name);
            await Assert.That(exception.Message).Contains(nameof(OtherId));
            await Assert.That(exception.Message).Contains(nameof(AccountId));
        }
    }

    [Test]
    public async Task ShouldAcceptStateWithDeclaredId() {
        var catalog = Create(c => c.Store().Stream<OtherId>("Other", Map, s => s.For<OtherIdState>()));

        await Assert.That(catalog.GetEntry(null)!.GetProfile(typeof(OtherIdState))!.IdType).IsEqualTo(typeof(OtherId));
    }

    [Test]
    public async Task ShouldRejectUnknownHandledEvent() {
        var exception = await AssertRejected(c => c.Store().State<UnknownEventState>(Map));

        await Assert.That(exception.Message).Contains(nameof(UnknownEventState));
        await Assert.That(exception.Message).Contains(nameof(UnknownEvent));

        await AssertRejected(c => c.Store().Stream<AccountId>("Account", Map, s => s.For<UnknownEventState>()));
    }

    [Test]
    public async Task ShouldRejectHandlerForConvertedContract() {
        var exception = await AssertRejected(c => c.Store().State<StoredContractState>(Map));

        await Assert.That(exception.Message).Contains(nameof(StoredContractState));
        await Assert.That(exception.Message).Contains(typeof(DepositV1).FullName!);
        await Assert.That(exception.Message).Contains(typeof(Deposited).FullName!);
    }

    [Test]
    public async Task ShouldAcceptRegisteredHandledEvent() {
        var typeMapper = new TypeMapper();
        typeMapper.AddType<UnknownEvent>("unknown-event");

        var catalog = PersistenceCatalog.Create(c => c.Store().State<UnknownEventState>(Map), typeMapper);

        await Assert.That(catalog.CoversState(typeof(UnknownEventState))).IsTrue();
    }

    [Test]
    public async Task ShouldAcceptHandledEventThatIsOnlyRead() {
        var readOnly = EventMap.Create(m => m.Read<DepositV1, Deposited>("account.deposited.v1", e => new(new Money(e.Cents / 100m))));

        var catalog = Create(c => c.Store().State<FraudDetectionState>(readOnly));

        await Assert.That(catalog.CoversState(typeof(FraudDetectionState))).IsTrue();
    }

    [Test]
    public async Task ShouldRegisterStoredTypes() {
        var typeMapper = new TypeMapper();

        PersistenceCatalog.Create(c => c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>()), typeMapper);

        await Assert.That(typeMapper.GetTypeName<DepositV2>()).IsEqualTo("account.deposited.v2");
        await Assert.That(typeMapper.GetTypeName<DepositV1>()).IsEqualTo("account.deposited.v1");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldUseNameFromTheMapOfAnotherStore(bool namedFirst) {
        var typeMapper = new TypeMapper();
        var nameless   = EventMap.Create(m => m.Read<DepositV1, Deposited>(e => new(new Money(e.Cents / 100m))));

        PersistenceCatalog.Create(
            c => {
                c.Store("first").State<FraudDetectionState>(namedFirst ? Map : nameless);
                c.Store("second").State<FraudDetectionState>(namedFirst ? nameless : Map);
            },
            typeMapper
        );

        await Assert.That(typeMapper.GetTypeName<DepositV1>()).IsEqualTo("account.deposited.v1");
    }

    [Test]
    public async Task ShouldWrapTypeRegistrationConflict() {
        var typeMapper = new TypeMapper();
        typeMapper.AddType<UnknownEvent>("account.deposited.v2");

        var exception = await Assert.That(() => PersistenceCatalog.Create(Configure, typeMapper)).Throws<PersistenceConfigurationException>();

        await Assert.That(exception!.InnerException).IsTypeOf<ArgumentException>();
        await Assert.That(exception.Message).Contains("store 'retail'");

        return;

        static void Configure(PersistenceCatalogBuilder c) {
            c.Store();
            c.Store("retail").State<AccountState>(Map);
        }
    }

    [Test]
    public async Task ShouldKeepStoresApart() {
        var catalog = Create(c => {
                c.Store("retail").Stream<AccountId>("Account", Map, s => s.For<AccountState>());
                c.Store("business").Stream<AccountId>("Ledger", Map, s => s.For<AccountState>());
            }
        );

        await Assert.That(GetName("retail")).IsEqualTo("Account-42");
        await Assert.That(GetName("business")).IsEqualTo("Ledger-42");
        await Assert.That(catalog.GetEntry("retail")!.Key).IsEqualTo("retail");
        await Assert.That(catalog.GetEntry(null)).IsNull();
        await Assert.That(catalog.GetEntry("unknown")).IsNull();

        return;

        string GetName(string key) => GetStreamName(catalog.GetEntry(key)!, new AccountId("42"));
    }

    [Test]
    public async Task ShouldUseNamingFunction() {
        var catalog = Create(c => c.Store().Stream<AccountId>(id => new($"accounts/{id.Value}"), Map, s => s.For<AccountState>()));

        await Assert.That(GetStreamName(catalog.GetEntry(null)!, new AccountId("42"))).IsEqualTo("accounts/42");
    }

    [Test]
    public async Task ShouldDescribeProfiles() {
        var catalog = Create(c => c.Store()
            .Stream<AccountId>("Account", Map, s => s.For<AccountState>())
            .State<FraudDetectionState>(Map)
        );

        var entry = catalog.GetEntry(null)!;

        await Assert.That(entry.Key).IsNull();
        await Assert.That(entry.GetProfile(typeof(AccountState))).IsEqualTo(new StateProfile(typeof(AccountState), typeof(AccountId), [], null, [], Map));
        await Assert.That(entry.GetProfile(typeof(FraudDetectionState))).IsEqualTo(new StateProfile(typeof(FraudDetectionState), null, [], null, [], Map));
        await Assert.That(entry.GetProfile(typeof(OtherIdState))).IsNull();
        await Assert.That(entry.GetStream(typeof(OtherId))).IsNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldKeepReplayPoints(bool withStream) {
        var catalog = Create(c => {
                if (withStream) c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>(Configure).For<FraudDetectionState>());
                else c.Store().State<AccountState>(Map, Configure).State<FraudDetectionState>(Map);
            }
        );

        var entry = catalog.GetEntry(null)!;

        await Assert.That(entry.GetProfile(typeof(AccountState))!.ReplayFrom).IsEquivalentTo([typeof(PeriodOpened), typeof(BalanceBroughtForward)]);
        await Assert.That(entry.GetProfile(typeof(FraudDetectionState))!.ReplayFrom).IsEmpty();

        return;

        // Repeating a replay point has no effect
        static void Configure(StateBuilder<AccountState> state)
            => state.ReplayFrom<PeriodOpened>().ReplayFrom<BalanceBroughtForward>().ReplayFrom<PeriodOpened>();
    }

    [Test]
    public async Task ShouldRejectReplayPointWithoutHandler() {
        var exception = await AssertRejected(
            c => c.Store().Stream<AccountId>("Account", Map, s => s.For<FraudDetectionState>(state => state.ReplayFrom<PeriodOpened>()))
        );

        await Assert.That(exception.Message).Contains(nameof(FraudDetectionState));
        await Assert.That(exception.Message).Contains(nameof(PeriodOpened));
    }

    [Test]
    public async Task ShouldRejectRulesAfterCatalogIsCreated() {
        StateBuilder<AccountState>? builder = null;

        Create(c => c.Store().State<AccountState>(Map, state => builder = state));

        await Assert.That(() => builder!.ReplayFrom<PeriodOpened>()).Throws<PersistenceConfigurationException>();
    }

    // Snapshots

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ShouldKeepSnapshotRule(bool withStream) {
        var catalog = Create(c => {
                if (withStream) c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>(Configure).For<FraudDetectionState>());
                else c.Store().State<AccountState>(Map, Configure).State<FraudDetectionState>(Map);
                c.Store("other").State<FraudDetectionState>(Map);
            }
        );

        var entry   = catalog.GetEntry(null)!;
        var profile = entry.GetProfile(typeof(AccountState))!;
        var rule    = profile.Snapshot!;

        await Assert.That(rule.EventType).IsEqualTo(typeof(BalanceBroughtForward));
        await Assert.That(rule.Every).IsEqualTo(100);
        await Assert.That(rule.OrAfter).IsEquivalentTo([typeof(DayClosed)]);
        await Assert.That(rule.Create(new AccountState())).IsEqualTo(new BalanceBroughtForward(new(0)));
        await Assert.That(profile.ReplayFrom).IsEquivalentTo([typeof(PeriodOpened)]);

        Type[] reserved = [typeof(BalanceBroughtForward), typeof(BalanceV1)];

        await Assert.That(profile.ReservedTypes).IsEquivalentTo(reserved);
        await Assert.That(entry.GetProfile(typeof(FraudDetectionState))!.ReservedTypes).IsEquivalentTo(reserved);
        await Assert.That(entry.GetProfile(typeof(FraudDetectionState))!.Snapshot).IsNull();
        await Assert.That(catalog.GetEntry("other")!.GetProfile(typeof(FraudDetectionState))!.ReservedTypes).IsEmpty();

        return;

        static void Configure(StateBuilder<AccountState> state)
            => state.Snapshot<BalanceBroughtForward>(s => new(s.Balance)).Every(100).OrAfter<DayClosed>().InSameStream().ReplayFrom<PeriodOpened>();
    }

    [Test]
    public async Task ShouldAllowSameSnapshotInAnotherStore() {
        var catalog = Create(c => {
                c.Store().State<AccountState>(Map, AddSnapshot);
                c.Store("other").State<AccountState>(Map, AddSnapshot);
            }
        );

        await Assert.That(catalog.GetEntry("other")!.GetProfile(typeof(AccountState))!.Snapshot).IsNotNull();
    }

    [Test]
    public async Task ShouldAllowSnapshotWithoutMapping() {
        var mapper = new TypeMapper();
        mapper.AddType<Total>("total");
        mapper.AddType<TotalReset>("total-reset");

        var catalog = PersistenceCatalog.Create(
            c => c.Store().State<TotalState>(Map, state => state.Snapshot<Total>(_ => new(0)).Every(1).OrAfter<TotalReset>().InSameStream()),
            mapper
        );

        await Assert.That(catalog.GetEntry(null)!.GetProfile(typeof(TotalState))!.ReservedTypes).IsEquivalentTo([typeof(Total)]);
    }

    [Test]
    public Task ShouldRejectSnapshotWithoutHandler()
        => AssertRuleRejected<FraudDetectionState>(state => state.Snapshot<BalanceBroughtForward>(_ => new(new(0))), nameof(BalanceBroughtForward));

    [Test]
    public Task ShouldRejectSecondSnapshot()
        => AssertRuleRejected<AccountState>(
            state => {
                AddSnapshot(state);
                state.Snapshot<PeriodOpened>(_ => new(0));
            },
            nameof(PeriodOpened)
        );

    [Test]
    public async Task ShouldRejectIncompleteSnapshot() {
        await AssertRuleRejected<AccountState>(state => Snapshot(state).Every(0), nameof(BalanceBroughtForward));
        await AssertRuleRejected<AccountState>(state => Snapshot(state).InSameStream(), "Every");
        await AssertRuleRejected<AccountState>(state => Snapshot(state).Every(1), "InSameStream");
    }

    [Test]
    public async Task ShouldRejectConflictingRules() {
        await AssertRuleRejected<AccountState>(state => Snapshot(state).Every(1).OrAfter<BalanceBroughtForward>(), nameof(BalanceBroughtForward));
        await AssertRuleRejected<AccountState>(state => Snapshot(state).Every(1).InSameStream().ReplayFrom<BalanceBroughtForward>(), nameof(BalanceBroughtForward));
        await AssertRuleRejected<AccountState>(state => Snapshot(state.ReplayFrom<BalanceBroughtForward>()), nameof(BalanceBroughtForward));
    }

    [Test]
    public async Task ShouldRejectRulesThatCannotBeStored() {
        var readOnly = EventMap.Create(m => m.Read<BalanceV1, BalanceBroughtForward>("balance", e => new(new(e.Amount)))
            .Read<DepositV1, DayClosed>("closed", _ => new())
            .Map<Deposited>("deposited")
            .Map<PeriodOpened>("opened")
        );
        await AssertRuleRejected<AccountState>(AddSnapshot, nameof(BalanceBroughtForward), readOnly);

        // The type mapper knows neither
        await AssertRuleRejected<AccountState>(state => Snapshot(state).Every(1).OrAfter<Total>().InSameStream(), nameof(Total));

        var closedOnRead = EventMap.Create(m => m.Map<BalanceBroughtForward>("balance")
            .Read<DepositV1, DayClosed>("closed", _ => new())
            .Map<Deposited>("deposited")
            .Map<PeriodOpened>("opened")
        );
        await AssertRuleRejected<AccountState>(state => Snapshot(state).Every(1).OrAfter<DayClosed>().InSameStream(), nameof(DayClosed), closedOnRead);
        // A contract that is read as another type cannot be written either
        await AssertRuleRejected<AccountState>(state => Snapshot(state).Every(1).OrAfter<DepositV1>().InSameStream(), nameof(DepositV1), closedOnRead);
    }

    [Test]
    public async Task ShouldRejectSnapshotOfAnotherState() {
        // Handles the snapshot type
        await AssertPairRejected<OtherAccountState>(Map, _ => { });
        // Replays from it
        await AssertPairRejected<OtherAccountState>(Map, state => state.ReplayFrom<BalanceBroughtForward>());
        // The same snapshot type
        await AssertPairRejected<OtherAccountState>(Map, state => state.Snapshot<BalanceBroughtForward>(_ => new(new(0))).Every(1).InSameStream());
        // Handles the stored contract
        await AssertPairRejected<ContractState>(EventMap.Create(m => m.Map<BalanceV1>("account.balance.v1")), _ => { });
        // The same stored contract
        await AssertPairRejected<TotalState>(
            EventMap.Create(m => m.Map<Total, BalanceV1>("account.balance.v1", e => new(e.Value), e => new(e.Amount))),
            state => state.Snapshot<Total>(_ => new(0)).Every(1).InSameStream()
        );
        // The stored contract is another event there, even though nothing handles it
        await AssertPairRejected<FraudDetectionState>(
            EventMap.Create(m => m.Map<Total, BalanceV1>("account.balance.v1", e => new(e.Value), e => new(e.Amount))
                .Map<Deposited, DepositV2>("account.deposited.v2", e => new(e.Amount.Value), e => new(new(e.Amount)))
            ),
            _ => { }
        );
        // Another event is stored as the domain type of the snapshot
        await AssertPairRejected<FraudDetectionState>(
            EventMap.Create(m => m.Map<Total, BalanceBroughtForward>("total", e => new(new(e.Value)), e => new(e.Balance.Value))
                .Map<Deposited, DepositV2>("account.deposited.v2", e => new(e.Amount.Value), e => new(new(e.Amount)))
            ),
            _ => { }
        );
        // Its own snapshot is due after it, so it would never be
        await AssertPairRejected<TotalState>(
            EventMap.Create(m => m.Map<Total>("total").Map<BalanceBroughtForward, BalanceV1>("account.balance.v1", e => new(e.Balance.Value), e => new(new(e.Amount)))),
            state => state.Snapshot<Total>(_ => new(0)).Every(1).OrAfter<BalanceBroughtForward>().InSameStream()
        );
    }

    [Test]
    public async Task ShouldReportAllIssuesAtOnce() {
        var typeMapper = new TypeMapper();
        typeMapper.AddType<Total>("account.deposited.v2");

        var exception = await Assert.That(() => PersistenceCatalog.Create(Configure, typeMapper)).Throws<PersistenceConfigurationException>();

        string[][] expected = [
            ["key cannot be blank"],
            ["prefix 'Bad-Prefix'"],
            [nameof(AccountId), "already has a stream declaration"],
            [nameof(OtherIdState), "identified by"],
            [nameof(FraudDetectionState), "already declared"],
            [nameof(FraudDetectionState), nameof(PeriodOpened), "cannot be replayed"],
            [nameof(AccountState), "every 0 events"],
            [nameof(AccountState), "after", "snapshot itself"],
            [nameof(AccountState), "InSameStream"],
            [nameof(UnknownEventState), nameof(UnknownEvent)],
            ["Cannot register", "account.deposited.v2"],
        ];

        foreach (var parts in expected) {
            await Assert.That(exception!.Issues.Count(x => parts.All(x.Contains))).IsEqualTo(1).Because(string.Join(", ", parts));
        }

        await Assert.That(exception!.Issues.Count).IsEqualTo(expected.Length);
        foreach (var issue in exception.Issues) await Assert.That(exception.Message).Contains(issue);

        return;

        static void Configure(PersistenceCatalogBuilder c) {
            c.Store(" ");
            c.Store("prefix").Stream<OtherId>("Bad-Prefix", Map, _ => { });
            c.Store()
                .Stream<AccountId>(
                    "Account",
                    Map,
                    s => s.For<AccountState>(state => Snapshot(state).Every(0).OrAfter<BalanceBroughtForward>())
                        .For<OtherIdState>()
                        .For<FraudDetectionState>(state => state.ReplayFrom<PeriodOpened>())
                )
                .Stream<AccountId>("Other", Map, _ => { })
                .State<FraudDetectionState>(Map)
                .State<UnknownEventState>(Map);
        }
    }

    [Test]
    public async Task ShouldReportEachCauseOnce() {
        // Both states also handle the shared snapshot
        var exception = await AssertRejected(
            c => c.Store()
                .State<AccountState>(Map, AddSnapshot)
                .State<OtherAccountState>(Map, state => state.Snapshot<BalanceBroughtForward>(_ => new(new(0))).Every(1).InSameStream())
        );
        await Assert.That(exception.Issues.Count).IsEqualTo(1);

        // The state handles its snapshot, which is neither in the map nor in the type mapper
        exception = await AssertRejected(
            c => c.Store().State<TotalState>(Map, state => state.Snapshot<Total>(_ => new(0)).Every(1).InSameStream())
        );
        await Assert.That(exception.Issues.Count).IsEqualTo(1);
        await Assert.That(exception.Message).IsEqualTo(exception.Issues[0]);

        // The same stored contract
        exception = await AssertRejected(
            c => c.Store()
                .State<AccountState>(Map, AddSnapshot)
                .State<TotalState>(
                    EventMap.Create(m => m.Map<Total, BalanceV1>("account.balance.v1", e => new(e.Value), e => new(e.Amount))),
                    state => state.Snapshot<Total>(_ => new(0)).Every(1).InSameStream()
                )
        );
        await Assert.That(exception.Issues.Count).IsEqualTo(1);
    }

    [Test]
    public async Task ShouldCheckRejectedDeclarations() {
        var secondState = await AssertRejected(
            c => c.Store().State<AccountState>(Map).State<AccountState>(Map, state => Snapshot(state).OrAfter<Total>())
        );
        await AssertIssues(secondState, "already declared", "Every", "InSameStream", nameof(Total));

        var secondSnapshot = await AssertRejected(
            c => c.Store().State<AccountState>(
                Map,
                state => {
                    AddSnapshot(state);
                    state.Snapshot<PeriodOpened>(_ => new(0)).OrAfter<Total>();
                }
            )
        );
        await AssertIssues(secondSnapshot, "already has", "Every", "InSameStream", nameof(Total));
    }

    [Test]
    public async Task ShouldReportConflictsWithSeveralStates() {
        // The last state shares the domain type with the first one, and the contract with the second one
        var exception = await AssertRejected(
            c => c.Store()
                .State<AccountState>(Map, AddSnapshot)
                .State<TotalState>(
                    EventMap.Create(m => m.Map<Total, TotalReset>("total", _ => new(), _ => new(0))),
                    state => state.Snapshot<Total>(_ => new(0)).Every(1).InSameStream()
                )
                .State<OtherAccountState>(
                    EventMap.Create(m => m.Map<BalanceBroughtForward, TotalReset>("total", _ => new(), _ => new(new(0)))),
                    state => state.Snapshot<BalanceBroughtForward>(_ => new(new(0))).Every(1).InSameStream()
                )
        );
        await AssertIssues(
            exception,
            $"{typeof(OtherAccountState).FullName} and {typeof(AccountState).FullName} use",
            $"{typeof(OtherAccountState).FullName} and {typeof(TotalState).FullName} use"
        );
    }

    static async Task AssertIssues(PersistenceConfigurationException exception, params string[] expected) {
        foreach (var part in expected) await Assert.That(exception.Issues.Count(x => x.Contains(part))).IsEqualTo(1).Because(part);
        await Assert.That(exception.Issues.Count).IsEqualTo(expected.Length);
    }

    [Test]
    public async Task ShouldRejectSnapshotRulesAfterCatalogIsCreated() {
        StateBuilder<AccountState>?    state    = null;
        SnapshotBuilder<AccountState>? snapshot = null;

        Create(c => c.Store().State<AccountState>(
                Map,
                s => {
                    state    = s;
                    snapshot = Snapshot(s).Every(1);
                    snapshot.InSameStream();
                }
            )
        );

        await Assert.That(() => state!.Snapshot<BalanceBroughtForward>(_ => new(new(0)))).Throws<PersistenceConfigurationException>();
        await Assert.That(() => snapshot!.Every(2)).Throws<PersistenceConfigurationException>();
        await Assert.That(() => snapshot!.OrAfter<DayClosed>()).Throws<PersistenceConfigurationException>();
        await Assert.That(() => snapshot!.InSameStream()).Throws<PersistenceConfigurationException>();
    }

    static SnapshotBuilder<AccountState> Snapshot(StateBuilder<AccountState> state) => state.Snapshot<BalanceBroughtForward>(s => new(s.Balance));

    static void AddSnapshot(StateBuilder<AccountState> state) => Snapshot(state).Every(100).InSameStream();

    static async Task AssertRuleRejected<TState>(Action<StateBuilder<TState>> configure, string expected, EventMap? map = null)
        where TState : State<TState>, new() {
        var exception = await AssertRejected(c => c.Store().State(map ?? Map, configure));

        await Assert.That(exception.Message).Contains(typeof(TState).Name);
        await Assert.That(exception.Message).Contains(expected);
    }

    // The order of the states must not matter
    static async Task AssertPairRejected<TState>(EventMap map, Action<StateBuilder<TState>> configure) where TState : State<TState>, new() {
        foreach (var exception in new[] {
                     await AssertRejected(c => c.Store().State<AccountState>(Map, AddSnapshot).State(map, configure)),
                     await AssertRejected(c => c.Store().State(map, configure).State<AccountState>(Map, AddSnapshot)),
                 }) {
            // With a shared contract, it names the first state that uses it for a snapshot
            await Assert.That(exception.Message.Contains(nameof(AccountState)) || exception.Message.Contains(typeof(TState).Name)).IsTrue();
            await Assert.That(exception.Message).Contains("snapshot");
        }
    }

    record Total(decimal Value);

    record TotalReset;

    record TotalState : State<TotalState> {
        public TotalState() => On<Total>((s, _) => s);
    }

    record OtherAccountState : State<OtherAccountState> {
        public OtherAccountState() => On<BalanceBroughtForward>((s, _) => s);
    }

    record ContractState : State<ContractState> {
        public ContractState() => On<BalanceV1>((s, _) => s);
    }

    [Test]
    public async Task ShouldKeepEmptyStore() {
        var catalog = Create(c => c.Store("archive"));

        await Assert.That(catalog.GetEntry("archive")).IsNotNull();
    }

    [Test]
    public async Task ShouldMergeDeclarationsForSameKey() {
        var catalog = Create(c => {
                c.Store("retail").Stream<AccountId>("Account", Map, s => s.For<AccountState>());
                c.Store("retail").State<FraudDetectionState>(Map);
            }
        );

        var entry = catalog.GetEntry("retail")!;

        await Assert.That(entry.GetProfile(typeof(AccountState))).IsNotNull();
        await Assert.That(entry.GetProfile(typeof(FraudDetectionState))).IsNotNull();
    }

    [Test]
    public async Task ShouldReportCoverageFromAnyEntry() {
        var catalog = Create(c => {
                c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>());
                c.Store("fraud").State<FraudDetectionState>(Map);
            }
        );

        await Assert.That(catalog.CoversState(typeof(AccountState))).IsTrue();
        await Assert.That(catalog.CoversState(typeof(FraudDetectionState))).IsTrue();
        await Assert.That(catalog.CoversState(typeof(OtherIdState))).IsFalse();
        await Assert.That(catalog.CoversId(typeof(AccountId))).IsTrue();
        await Assert.That(catalog.CoversId(typeof(OtherId))).IsFalse();
    }

    [Test]
    public async Task ShouldFreezeCapturedBuilders() {
        PersistenceCatalogBuilder? catalogBuilder = null;
        LogicalStoreBuilder?       storeBuilder   = null;
        StreamBuilder<AccountId>?  streamBuilder  = null;

        var catalog = Create(c => {
                catalogBuilder = c;
                storeBuilder   = c.Store();
                storeBuilder.Stream<AccountId>("Account", Map, s => streamBuilder = s.For<AccountState>());
            }
        );

        await AssertThrows(() => catalogBuilder!.Store());
        await AssertThrows(() => catalogBuilder!.Store("other"));
        await AssertThrows(() => storeBuilder!.State<FraudDetectionState>(Map));
        await AssertThrows(() => storeBuilder!.Stream<OtherId>("Other", Map, _ => { }));
        await AssertThrows(() => streamBuilder!.For<FraudDetectionState>());
        await Assert.That(catalog.CoversState(typeof(FraudDetectionState))).IsFalse();
        await Assert.That(catalog.CoversId(typeof(OtherId))).IsFalse();

        return;

        static async Task AssertThrows(Action action) => await Assert.That(action).Throws<PersistenceConfigurationException>();
    }

    [Test]
    public async Task ShouldRejectLegacyMapForDeclaredId() {
        // The declaration is in a keyed store, the check covers all of them
        var catalog = Create(c => {
                c.Store();
                c.Store("retail").Stream<AccountId>("Account", Map, s => s.For<AccountState>());
            }
        );

        var conflicting = new StreamNameMap();
        conflicting.Register<AccountId>(id => new($"Legacy-{id.Value}"));

        var unrelated = new StreamNameMap();
        unrelated.Register<OtherId>(id => new($"Legacy-{id.Value}"));

        var exception = await Assert.That(() => catalog.RejectLegacyMap(conflicting)).Throws<PersistenceConfigurationException>();

        await Assert.That(exception!.Message).Contains(nameof(AccountId));
        await Assert.That(() => catalog.RejectLegacyMap(new())).ThrowsNothing();
        await Assert.That(() => catalog.RejectLegacyMap(unrelated)).ThrowsNothing();
    }

    static PersistenceCatalog Create(Action<PersistenceCatalogBuilder> configure) => PersistenceCatalog.Create(configure, new TypeMapper());

    static async Task<PersistenceConfigurationException> AssertRejected(Action<PersistenceCatalogBuilder> configure) {
        var exception = await Assert.That(() => Create(configure)).Throws<PersistenceConfigurationException>();

        return exception!;
    }

    static string GetStreamName<TId>(StoreEntry entry, TId id) where TId : Id
        => ((StreamDescription<TId>)entry.GetStream(typeof(TId))!).GetName(id);

    record OtherId(string Value) : Id(Value);

    record OtherIdState : State<OtherIdState, OtherId>;

    abstract record IntermediateState<T> : State<T, OtherId> where T : IntermediateState<T>;

    record DerivedOtherIdState : IntermediateState<DerivedOtherIdState>;

    record StoredContractState : State<StoredContractState> {
        public StoredContractState() => On<DepositV1>((s, _) => s);
    }

    // ReSharper disable once ClassNeverInstantiated.Local
    record UnknownEvent;

    record UnknownEventState : State<UnknownEventState> {
        public UnknownEventState() => On<UnknownEvent>((s, _) => s);
    }
}
