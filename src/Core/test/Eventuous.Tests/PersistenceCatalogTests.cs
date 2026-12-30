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
        await Assert.That(entry.GetProfile(typeof(AccountState))).IsEqualTo(new StateProfile(typeof(AccountState), typeof(AccountId), [], Map));
        await Assert.That(entry.GetProfile(typeof(FraudDetectionState))).IsEqualTo(new StateProfile(typeof(FraudDetectionState), null, [], Map));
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
