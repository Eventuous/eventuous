// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sut.Domain.Accounts;

namespace Eventuous.Tests;

public class StreamResolverTests {
    static readonly EventMap  Map = AccountEventMap.Create();
    static readonly AccountId Id  = new("42");

    // Two stores with different names, the default store isn't declared
    static readonly PersistenceCatalog TwoStores = Create(c => {
            c.Store("retail").Stream<AccountId>("Account", Map, s => s.For<AccountState>());
            c.Store("business").Stream<AccountId>("Ledger", Map, s => s.For<AccountState>());
        }
    );

    static readonly PersistenceCatalog Accounts  = Create(c => c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>()));
    static readonly PersistenceCatalog StateOnly = Create(c => c.Store().State<AccountState>(Map));

    [Test]
    [Arguments("42", "Account-42")]
    [Arguments("eu-42", "Account-eu-42")]
    public async Task ShouldUsePrefix(string id, string expected) {
        var store = Bind(Accounts);

        await AssertDeclared(StreamResolver.ForId<AccountState, AccountId>(Accounts, store, store, new(id), new(), UnexpectedLegacyName), expected, Accounts);
        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(Accounts, store, store, new(id)), expected, Accounts);
    }

    [Test]
    public async Task ShouldUseNamingFunction() {
        var catalog = Create(c => c.Store().Stream<AccountId>(id => new($"accounts/{id.Value}"), Map, s => s.For<AccountState>()));
        var store   = Bind(catalog);

        await AssertDeclared(StreamResolver.ForId<AccountState, AccountId>(catalog, store, store, Id, null, UnexpectedLegacyName), "accounts/42", catalog);
        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(catalog, store, store, Id), "accounts/42", catalog);
    }

    [Test]
    [Arguments("retail", "Account-42")]
    [Arguments("business", "Ledger-42")]
    public async Task ShouldUseRuleOfSelectedStore(string key, string expected) {
        var store = Bind(TwoStores, key);

        await AssertDeclared(StreamResolver.ForId<AccountState, AccountId>(TwoStores, store, store, Id, null, UnexpectedLegacyName), expected, TwoStores, key);
        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(TwoStores, store, store, Id), expected, TwoStores, key);
    }

    [Test]
    public async Task ShouldResolveWithOneEndpoint() {
        var reader = Reader().WithPersistence(TwoStores, "retail");
        var writer = Writer().WithPersistence(TwoStores, "retail");

        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(TwoStores, reader, null, Id), "Account-42", TwoStores, "retail");
        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(TwoStores, null, writer, Id), "Account-42", TwoStores, "retail");
        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(TwoStores, reader, writer, Id), "Account-42", TwoStores, "retail");
    }

    [Test]
    public async Task ShouldKeepPhysicalName() {
        var store = Bind(Accounts);

        await AssertDeclared(StreamResolver.ForStream<AccountState>(Accounts, store, store, new("Legacy-42")), "Legacy-42", Accounts);
    }

    [Test]
    public async Task ShouldKeepLegacyNameForStateOnlyProfile() {
        var store = Bind(StateOnly);
        var map   = new StreamNameMap();
        map.Register<AccountId>(id => new($"Mapped-{id.Value}"));

        await AssertDeclared(StreamResolver.ForId<AccountState, AccountId>(StateOnly, store, store, Id, map, LegacyName), "Legacy-42", StateOnly);
        await AssertDeclared(StreamResolver.ForStream<AccountState>(StateOnly, store, store, new("Other-42")), "Other-42", StateOnly);
    }

    [Test]
    public async Task ShouldKeepLegacyNameWithoutCatalog() {
        var store = new RecordingStore();

        await AssertLegacy(StreamResolver.ForId<AccountState, AccountId>(null, store, store, Id, null, LegacyName));
        await AssertLegacy(StreamResolver.ForStream<AccountState>(null, store, store, new("Legacy-42")));
    }

    [Test]
    public async Task ShouldKeepLegacyNameForUnrelatedStateAndId() {
        var bound   = Bind(Accounts);
        var unbound = new RecordingStore();

        await AssertLegacy(StreamResolver.ForId<AccountLimitsState, OtherId>(Accounts, bound, bound, new("42"), null, LegacyName));
        await AssertLegacy(StreamResolver.ForId<AccountLimitsState, OtherId>(Accounts, unbound, unbound, new("42"), null, LegacyName));
        await AssertLegacy(StreamResolver.ForStream<AccountLimitsState>(Accounts, bound, bound, new("Legacy-42")));
        await AssertLegacy(StreamResolver.ForStream<AccountLimitsState>(Accounts, unbound, unbound, new("Legacy-42")));
    }

    [Test]
    public async Task ShouldIgnoreMapForUnrelatedId() {
        var store = Bind(Accounts);
        var map   = new StreamNameMap();
        map.Register<OtherId>(id => new($"Other-{id.Value}"));

        await AssertDeclared(StreamResolver.ForId<AccountState, AccountId>(Accounts, store, store, Id, map, UnexpectedLegacyName), "Account-42", Accounts);
    }

    [Test]
    public async Task ShouldRejectUnboundEndpoint() {
        var store   = Bind(Accounts);
        var unbound = new RecordingStore();

        await AssertRejectedByAll(Accounts, unbound, store, "reader", nameof(RecordingStore), "not bound", nameof(AccountState));
        await AssertRejectedByAll(Accounts, unbound, null, "reader", nameof(RecordingStore), "not bound", nameof(AccountState));
        await AssertRejectedByAll(Accounts, store, unbound, "writer", nameof(RecordingStore), "not bound", nameof(AccountState));
        await AssertRejectedByAll(Accounts, null, unbound, "writer", nameof(RecordingStore), "not bound", nameof(AccountState));
    }

    [Test]
    public async Task ShouldRejectUnboundEndpointWhenOnlyIdIsCovered()
        => await AssertRejected(
            () => StreamResolver.ForId<AccountLimitsState, AccountId>(Accounts, new RecordingStore(), null, Id, null, UnexpectedLegacyName),
            "not bound",
            nameof(AccountId)
        );

    [Test]
    public async Task ShouldRejectMissingEndpoints() => await AssertRejectedByAll(Accounts, null, null, "No event reader or writer", nameof(AccountState));

    [Test]
    public async Task ShouldRejectEndpointsOfDifferentStores()
        => await AssertRejectedByAll(
            TwoStores,
            Reader().WithPersistence(TwoStores, "retail"),
            Writer().WithPersistence(TwoStores, "business"),
            "store 'retail'",
            "store 'business'",
            nameof(AccountState)
        );

    [Test]
    public async Task ShouldUseCatalogOfReader() {
        var reader = Reader().WithPersistence(TwoStores, "business");

        await AssertDeclared(StreamResolver.ForStream<AccountState>(null, reader, null, new("Legacy-42")), "Legacy-42", TwoStores, "business");
        await AssertDeclared(StreamResolver.ForId<AccountState, AccountId>(null, reader, null, Id, null, UnexpectedLegacyName), "Ledger-42", TwoStores, "business");
        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(null, reader, null, Id), "Ledger-42", TwoStores, "business");
    }

    [Test]
    public async Task ShouldUseCatalogOfWriter() {
        var writer = Writer().WithPersistence(TwoStores, "business");

        await AssertDeclared(StreamResolver.ForStream<AccountState>(null, null, writer, new("Legacy-42")), "Legacy-42", TwoStores, "business");
        await AssertDeclared(StreamResolver.ForId<AccountState, AccountId>(null, null, writer, Id, null, UnexpectedLegacyName), "Ledger-42", TwoStores, "business");
        await AssertDeclared(StreamResolver.ForDeclaredId<AccountState, AccountId>(null, null, writer, Id), "Ledger-42", TwoStores, "business");
    }

    [Test]
    public async Task ShouldRejectEndpointOfAnotherCatalog() {
        await AssertRejectedByAll(Accounts, Bind(StateOnly), null, "another persistence catalog", nameof(AccountState));
        await AssertRejectedByAll(Accounts, null, Bind(StateOnly), "another persistence catalog", nameof(AccountState));
        await AssertRejectedByAll(null, Bind(Accounts), Bind(StateOnly), "another persistence catalog", nameof(AccountState));
    }

    [Test]
    public async Task ShouldRejectEndpointOfAnotherCatalogForUnrelatedState() {
        var store = Bind(StateOnly);

        string[] expected = ["another persistence catalog", nameof(AccountLimitsState)];

        await AssertRejected(() => StreamResolver.ForStream<AccountLimitsState>(Accounts, store, store, new("Legacy-42")), expected);
        await AssertRejected(() => StreamResolver.ForId<AccountLimitsState, OtherId>(Accounts, store, store, new("42"), null, UnexpectedLegacyName), expected);
        await AssertRejected(() => StreamResolver.ForDeclaredId<AccountLimitsState, OtherId>(Accounts, store, store, new("42")), expected);
    }

    [Test]
    public async Task ShouldRejectStoreWithoutDeclaration() {
        var catalog = Create(c => {
                c.Store("retail").Stream<AccountId>("Account", Map, s => s.For<AccountState>());
                c.Store("business").State<FraudDetectionState>(Map);
            }
        );
        var business = Bind(catalog, "business");

        await AssertRejected(
            () => StreamResolver.ForId<AccountState, AccountId>(catalog, business, business, Id, null, UnexpectedLegacyName),
            nameof(AccountId),
            "no stream declaration in store 'business'"
        );
        await AssertRejected(
            () => StreamResolver.ForDeclaredId<AccountState, AccountId>(catalog, business, business, Id),
            nameof(AccountId),
            "no stream declaration in store 'business'"
        );
        await AssertRejected(
            () => StreamResolver.ForStream<AccountState>(catalog, business, business, new("Legacy-42")),
            nameof(AccountState),
            "not declared in store 'business'"
        );
        // The ID type isn't covered, but the state is
        await AssertRejected(
            () => StreamResolver.ForId<AccountState, OtherId>(catalog, business, business, new("42"), null, UnexpectedLegacyName),
            nameof(AccountState),
            "not declared in store 'business'"
        );
    }

    [Test]
    public async Task ShouldTreatEmptyDefaultEntriesAsOneEntry()
        => await AssertRejected(
            () => StreamResolver.ForDeclaredId<AccountState, AccountId>(
                TwoStores,
                Reader().WithPersistence(TwoStores),
                Writer().WithPersistence(TwoStores),
                Id
            ),
            nameof(AccountId),
            "no stream declaration in the default store"
        );

    [Test]
    public async Task ShouldRejectStateOutsideStream() {
        var catalog = Create(c => c.Store().Stream<AccountId>("Account", Map, s => s.For<AccountState>()).State<FraudDetectionState>(Map));
        var store   = Bind(catalog);

        await AssertOutside<AccountLimitsState>();
        // Declared in the same store, but not in the stream
        await AssertOutside<FraudDetectionState>();

        return;

        async Task AssertOutside<TState>() {
            string[] expected = [typeof(TState).Name, nameof(AccountId), "not declared in the stream", "the default store"];

            await AssertRejected(() => StreamResolver.ForId<TState, AccountId>(catalog, store, store, Id, null, UnexpectedLegacyName), expected);
            await AssertRejected(() => StreamResolver.ForDeclaredId<TState, AccountId>(catalog, store, store, Id), expected);
        }
    }

    [Test]
    public async Task ShouldRejectStateOfAnotherId() {
        var store = Bind(Accounts);

        string[] expected = [nameof(AccountState), nameof(AccountId), nameof(OtherId), "the default store"];

        await AssertRejected(() => StreamResolver.ForId<AccountState, OtherId>(Accounts, store, store, new("42"), null, UnexpectedLegacyName), expected);
        await AssertRejected(() => StreamResolver.ForDeclaredId<AccountState, OtherId>(Accounts, store, store, new("42")), expected);
    }

    [Test]
    public async Task ShouldRejectLegacyMapForDeclaredId() {
        var store = Bind(Accounts);
        var map   = new StreamNameMap();
        map.Register<AccountId>(id => new($"Legacy-{id.Value}"));

        await AssertRejected(
            () => StreamResolver.ForId<AccountState, AccountId>(Accounts, store, store, Id, map, UnexpectedLegacyName),
            nameof(AccountId),
            nameof(StreamNameMap)
        );
    }

    [Test]
    public async Task ShouldRequireDeclarationForDeclaredId() {
        var store     = new RecordingStore();
        var bound     = Bind(Accounts);
        var stateOnly = Bind(StateOnly);

        await AssertRejected(
            () => StreamResolver.ForDeclaredId<AccountState, AccountId>(null, store, store, Id),
            nameof(AccountId),
            "no persistence catalog"
        );
        await AssertRejected(
            () => StreamResolver.ForDeclaredId<AccountLimitsState, OtherId>(Accounts, bound, bound, new("42")),
            nameof(OtherId),
            "no stream declaration in the persistence catalog"
        );
        await AssertRejected(
            () => StreamResolver.ForDeclaredId<AccountState, AccountId>(StateOnly, stateOnly, stateOnly, Id),
            nameof(AccountId),
            "no stream declaration in the default store"
        );
    }

    [Test]
    public async Task ShouldRejectEmptyName() {
        var catalog = Create(c => c.Store("retail").Stream<AccountId>(_ => default, Map, s => s.For<AccountState>()));
        var store   = Bind(catalog, "retail");

        string[] expected = [nameof(AccountId), "'42'", "store 'retail'", "empty"];

        await AssertRejected(() => StreamResolver.ForId<AccountState, AccountId>(catalog, store, store, Id, null, UnexpectedLegacyName), expected);
        await AssertRejected(() => StreamResolver.ForDeclaredId<AccountState, AccountId>(catalog, store, store, Id), expected);
    }

    [Test]
    public async Task ShouldRejectEmptyPhysicalName() {
        var store = Bind(TwoStores, "retail");

        await AssertRejected(
            () => StreamResolver.ForStream<AccountState>(TwoStores, store, store, default),
            nameof(AccountState),
            "store 'retail'",
            "empty"
        );
    }

    [Test]
    public async Task ShouldRejectEmptyLegacyNameForStateOnlyProfile() {
        var store = Bind(StateOnly);

        await AssertRejected(
            () => StreamResolver.ForId<AccountState, AccountId>(StateOnly, store, store, Id, null, () => default),
            nameof(AccountState),
            nameof(AccountId),
            "'42'",
            "the default store",
            "empty"
        );
    }

    [Test]
    public async Task ShouldKeepEmptyNameWithoutProfile() {
        var store = Bind(Accounts);

        await AssertEmpty(StreamResolver.ForStream<AccountState>(null, null, null, default));
        await AssertEmpty(StreamResolver.ForStream<AccountLimitsState>(Accounts, store, store, default));
        await AssertEmpty(StreamResolver.ForId<AccountState, AccountId>(null, null, null, Id, null, () => default));
        await AssertEmpty(StreamResolver.ForId<AccountLimitsState, OtherId>(Accounts, store, store, new("42"), null, () => default));

        return;

        static async Task AssertEmpty(PersistenceTarget target) => await Assert.That(target == default).IsTrue();
    }

    [Test]
    public async Task ShouldWrapInvalidName() {
        var catalog = Create(c => c.Store("retail").Stream<AccountId>(_ => new(""), Map, s => s.For<AccountState>()));
        var store   = Bind(catalog, "retail");

        await AssertWrapped(() => StreamResolver.ForId<AccountState, AccountId>(catalog, store, store, Id, null, UnexpectedLegacyName));
        await AssertWrapped(() => StreamResolver.ForDeclaredId<AccountState, AccountId>(catalog, store, store, Id));

        return;

        static async Task AssertWrapped(Func<PersistenceTarget> resolve) {
            var exception = await Assert.That(() => { resolve(); }).Throws<PersistenceConfigurationException>();

            await Assert.That(exception!.InnerException).IsTypeOf<InvalidStreamName>();
            await Assert.That(exception.Message).Contains(nameof(AccountId));
            await Assert.That(exception.Message).Contains("'42'");
            await Assert.That(exception.Message).Contains("store 'retail'");
        }
    }

    [Test]
    public async Task ShouldPropagateOtherExceptionsOfNamingFunction() {
        var catalog = Create(c => c.Store().Stream<AccountId>(_ => throw new FormatException("Bad ID"), Map, s => s.For<AccountState>()));
        var store   = Bind(catalog);

        await Assert.That(() => { StreamResolver.ForDeclaredId<AccountState, AccountId>(catalog, store, store, Id); }).Throws<FormatException>();
    }

    [Test]
    public async Task ShouldRejectLegacyNameForStateWithStreamInAnotherStore() {
        var catalog = Create(c => {
                c.Store("retail").Stream<AccountId>("Account", Map, s => s.For<AccountState>());
                c.Store("business").State<AccountState>(Map);
            }
        );
        var business = Bind(catalog, "business");

        await AssertRejected(
            () => StreamResolver.ForId<AccountState, OtherId>(catalog, business, business, new("42"), null, UnexpectedLegacyName),
            nameof(AccountState),
            nameof(OtherId),
            "store 'business'",
            "another store"
        );
        await AssertDeclared(StreamResolver.ForStream<AccountState>(catalog, business, business, new("Legacy-42")), "Legacy-42", catalog, "business");
    }

    [Test]
    public async Task ShouldRejectUnboundEndpointWithoutCatalog() {
        var store   = Bind(Accounts);
        var unbound = new RecordingStore();

        await AssertRejectedByAll(null, unbound, store, "reader", nameof(RecordingStore), "not bound", nameof(AccountState));
        await AssertRejectedByAll(null, store, unbound, "writer", nameof(RecordingStore), "not bound", nameof(AccountState));
    }

    [Test]
    public async Task ShouldGetCatalog() {
        var store   = Bind(Accounts);
        var unbound = new RecordingStore();

        await Assert.That(StreamResolver.GetCatalog(null, null, null)).IsNull();
        await Assert.That(StreamResolver.GetCatalog(null, unbound, unbound)).IsNull();
        await Assert.That(StreamResolver.GetCatalog(null, store, null)).IsSameReferenceAs(Accounts);
        await Assert.That(StreamResolver.GetCatalog(null, null, store)).IsSameReferenceAs(Accounts);
        await Assert.That(StreamResolver.GetCatalog(null, unbound, store)).IsSameReferenceAs(Accounts);
        await Assert.That(StreamResolver.GetCatalog(Accounts, unbound, unbound)).IsSameReferenceAs(Accounts);
        await Assert.That(StreamResolver.GetCatalog(Accounts, store, store)).IsSameReferenceAs(Accounts);
    }

    [Test]
    public async Task ShouldRejectDifferentCatalogs() {
        var accounts  = Bind(Accounts);
        var stateOnly = Bind(StateOnly);

        await AssertConflict(null, accounts, stateOnly);
        await AssertConflict(Accounts, stateOnly, null);
        await AssertConflict(Accounts, null, stateOnly);
        await AssertConflict(Accounts, accounts, stateOnly);

        return;

        static async Task AssertConflict(PersistenceCatalog? current, IEventReader? reader, IEventWriter? writer) {
            var exception = await Assert.That(() => { StreamResolver.GetCatalog(current, reader, writer); }).Throws<PersistenceConfigurationException>();

            await Assert.That(exception!.Message).Contains("another persistence catalog");
        }
    }

    [Test]
    public async Task ShouldRejectUnknownKey() {
        await AssertUnknown(() => new RecordingStore().WithPersistence(TwoStores, "wholesale"));
        await AssertUnknown(() => Reader().WithPersistence(TwoStores, "wholesale"));
        await AssertUnknown(() => Writer().WithPersistence(TwoStores, "wholesale"));

        return;

        static async Task AssertUnknown(Func<object> bind) => await AssertBindingRejected(bind, "store 'wholesale'", "not declared");
    }

    [Test]
    public async Task ShouldKeepExistingBinding() {
        IEventStore store        = Bind(TwoStores, "retail");
        var         reader       = Reader().WithPersistence(TwoStores, "retail");
        var         writer       = Writer().WithPersistence(TwoStores, "retail");
        var         defaultStore = Bind(TwoStores);

        await Assert.That(store.WithPersistence(TwoStores, "retail")).IsSameReferenceAs(store);
        await Assert.That(((IEventReader)store).WithPersistence(TwoStores, "retail")).IsSameReferenceAs(store);
        await Assert.That(((IEventWriter)store).WithPersistence(TwoStores, "retail")).IsSameReferenceAs(store);
        await Assert.That(reader.WithPersistence(TwoStores, "retail")).IsSameReferenceAs(reader);
        await Assert.That(writer.WithPersistence(TwoStores, "retail")).IsSameReferenceAs(writer);
        await Assert.That(defaultStore.WithPersistence(TwoStores)).IsSameReferenceAs(defaultStore);
    }

    [Test]
    public async Task ShouldRejectAnotherBinding() {
        var store  = Bind(TwoStores, "retail");
        var reader = Reader().WithPersistence(TwoStores, "retail");
        var writer = Writer().WithPersistence(TwoStores, "retail");

        await AssertBindingRejected(() => store.WithPersistence(TwoStores, "business"), "already bound to store 'retail'", "store 'business'");
        await AssertBindingRejected(() => reader.WithPersistence(TwoStores, "business"), "already bound to store 'retail'", "store 'business'");
        await AssertBindingRejected(() => writer.WithPersistence(TwoStores, "business"), "already bound to store 'retail'", "store 'business'");
        await AssertBindingRejected(() => store.WithPersistence(TwoStores), "already bound to store 'retail'", "the default store");
        await AssertBindingRejected(() => Bind(Accounts).WithPersistence(StateOnly), "already bound", "another persistence catalog");
    }

    [Test]
    public async Task ShouldForwardStoreOperations(CancellationToken cancellationToken) {
        var inner = new RecordingStore();
        var store = inner.WithPersistence(Accounts);

        await AssertReadsForwarded(inner, store, cancellationToken);
        await AssertAppendsForwarded(inner, store, cancellationToken);

        StreamName stream   = new("Account-42");
        var        version  = new ExpectedStreamVersion(5);
        var        position = new StreamTruncatePosition(3);

        await Assert.That(await store.StreamExists(stream, cancellationToken)).IsTrue();
        await AssertCall(inner, nameof(IEventStore.StreamExists), stream, cancellationToken);

        await Assert.That(store.TruncateStream(stream, position, version, cancellationToken)).IsSameReferenceAs(inner.Completion);
        await AssertCall(inner, nameof(IEventStore.TruncateStream), stream, position, version, cancellationToken);

        await Assert.That(store.DeleteStream(stream, version, cancellationToken)).IsSameReferenceAs(inner.Completion);
        await AssertCall(inner, nameof(IEventStore.DeleteStream), stream, version, cancellationToken);
    }

    [Test]
    public async Task ShouldForwardReaderOperations(CancellationToken cancellationToken) {
        var inner = new RecordingStore();

        await AssertReadsForwarded(inner, ((IEventReader)inner).WithPersistence(Accounts), cancellationToken);
    }

    [Test]
    public async Task ShouldForwardWriterOperations(CancellationToken cancellationToken) {
        var inner = new RecordingStore();

        await AssertAppendsForwarded(inner, ((IEventWriter)inner).WithPersistence(Accounts), cancellationToken);
    }

    static async Task AssertReadsForwarded(RecordingStore inner, IEventReader reader, CancellationToken cancellationToken) {
        StreamName stream = new("Account-42");
        var        start  = new StreamReadPosition(7);

        await Assert.That(ReferenceEquals(reader.ReadEvents(stream, start, 10, cancellationToken), inner.Events)).IsTrue();
        await AssertCall(inner, nameof(IEventReader.ReadEvents), stream, start, 10, cancellationToken);

        await Assert.That(ReferenceEquals(reader.ReadEventsBackwards(stream, start, 11, cancellationToken), inner.Events)).IsTrue();
        await AssertCall(inner, nameof(IEventReader.ReadEventsBackwards), stream, start, 11, cancellationToken);
    }

    static async Task AssertAppendsForwarded(RecordingStore inner, IEventWriter writer, CancellationToken cancellationToken) {
        StreamName        stream  = new("Account-42");
        var               version = new ExpectedStreamVersion(5);
        NewStreamEvent[]  events  = [new(Guid.NewGuid(), new Deposited(new(1)), new())];
        NewStreamAppend[] appends = [new(stream, version, events), new(new("Account-43"), version, events)];

        await Assert.That(await writer.AppendEvents(stream, version, events, cancellationToken)).IsSameReferenceAs(inner.Result);
        await AssertCall(inner, nameof(IEventWriter.AppendEvents), stream, version, events, cancellationToken);

        // The default implementation would append to each stream separately
        await Assert.That(ReferenceEquals(await writer.AppendEvents(appends, cancellationToken), inner.Results)).IsTrue();
        await AssertCall(inner, nameof(IEventWriter.AppendEvents), appends, cancellationToken);
    }

    static async Task AssertCall(RecordingStore store, params object[] expected) {
        await Assert.That(store.Calls.Count).IsEqualTo(1);
        await Assert.That(store.Calls[0].SequenceEqual(expected)).IsTrue();
        store.Calls.Clear();
    }

    static async Task AssertDeclared(PersistenceTarget target, string stream, PersistenceCatalog catalog, string? key = null) {
        await Assert.That(target.Stream.ToString()).IsEqualTo(stream);
        await Assert.That(target.Profile).IsNotNull();
        await Assert.That(target.Profile).IsSameReferenceAs(catalog.GetEntry(key)!.GetProfile(typeof(AccountState)));
    }

    static async Task AssertLegacy(PersistenceTarget target) {
        await Assert.That(target.Stream.ToString()).IsEqualTo("Legacy-42");
        await Assert.That(target.Profile).IsNull();
    }

    static async Task AssertRejectedByAll(PersistenceCatalog? catalog, IEventReader? reader, IEventWriter? writer, params string[] expected) {
        await AssertRejected(() => StreamResolver.ForStream<AccountState>(catalog, reader, writer, new("Legacy-42")), expected);
        await AssertRejected(() => StreamResolver.ForId<AccountState, AccountId>(catalog, reader, writer, Id, null, UnexpectedLegacyName), expected);
        await AssertRejected(() => StreamResolver.ForDeclaredId<AccountState, AccountId>(catalog, reader, writer, Id), expected);
    }

    static async Task AssertRejected(Func<PersistenceTarget> resolve, params string[] expected) => await AssertBindingRejected(() => resolve(), expected);

    static async Task AssertBindingRejected(Func<object> action, params string[] expected) {
        var exception = await Assert.That(() => { action(); }).Throws<PersistenceConfigurationException>();

        foreach (var text in expected) await Assert.That(exception!.Message).Contains(text);
    }

    static StreamName LegacyName() => new("Legacy-42");

    static StreamName UnexpectedLegacyName() => throw new InvalidOperationException("Legacy name must not be evaluated");

    static PersistenceCatalog Create(Action<PersistenceCatalogBuilder> configure) => PersistenceCatalog.Create(configure, new TypeMapper());

    static IEventStore Bind(PersistenceCatalog catalog, string? key = null) => new RecordingStore().WithPersistence(catalog, key);

    static IEventReader Reader() => new RecordingStore();

    static IEventWriter Writer() => new RecordingStore();

    record OtherId(string Value) : Id(Value);

    // ReSharper disable once ClassNeverInstantiated.Local
    record AccountLimitsState : State<AccountLimitsState>;

    class RecordingStore : IEventStore {
        public List<object[]>                Calls      { get; } = [];
        public IAsyncEnumerable<StreamEvent> Events     { get; } = NoEvents();
        public AppendEventsResult            Result     { get; } = new(1, 2);
        public AppendEventsResult[]          Results    { get; } = [new(3, 4), new(5, 6)];
        public Task                          Completion { get; } = new TaskCompletionSource().Task;

        public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
            Calls.Add([nameof(ReadEvents), stream, start, count, cancellationToken]);

            return Events;
        }

        public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
            Calls.Add([nameof(ReadEventsBackwards), stream, start, count, cancellationToken]);

            return Events;
        }

        public Task<AppendEventsResult> AppendEvents(
                StreamName                          stream,
                ExpectedStreamVersion               expectedVersion,
                IReadOnlyCollection<NewStreamEvent> events,
                CancellationToken                   cancellationToken
            ) {
            Calls.Add([nameof(AppendEvents), stream, expectedVersion, events, cancellationToken]);

            return Task.FromResult(Result);
        }

        public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken) {
            Calls.Add([nameof(AppendEvents), appends, cancellationToken]);

            return Task.FromResult(Results);
        }

        public Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken) {
            Calls.Add([nameof(StreamExists), stream, cancellationToken]);

            return Task.FromResult(true);
        }

        public Task TruncateStream(
                StreamName             stream,
                StreamTruncatePosition truncatePosition,
                ExpectedStreamVersion  expectedVersion,
                CancellationToken      cancellationToken
            ) {
            Calls.Add([nameof(TruncateStream), stream, truncatePosition, expectedVersion, cancellationToken]);

            return Completion;
        }

        public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken) {
            Calls.Add([nameof(DeleteStream), stream, expectedVersion, cancellationToken]);

            return Completion;
        }

        static async IAsyncEnumerable<StreamEvent> NoEvents() {
            await Task.CompletedTask;

            yield break;
        }
    }
}
