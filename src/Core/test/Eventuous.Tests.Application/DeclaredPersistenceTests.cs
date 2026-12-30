// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Persistence;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;

namespace Eventuous.Tests.Application;

public class DeclaredPersistenceTests {
    const string Retail   = "retail";
    const string Business = "business";
    const string Archive  = "archive";

    static readonly StreamName Stream = new("Account-42");

    static readonly ExpectedState[] AllStates = [ExpectedState.New, ExpectedState.Existing, ExpectedState.Any];

    readonly TypeMapper         _typeMapper = new();
    readonly PersistenceCatalog _catalog;
    readonly RecordingStore     _raw = new();
    readonly IEventStore        _store;

    public DeclaredPersistenceTests() {
        _catalog = CreateCatalog(_typeMapper);
        _store   = _raw.WithPersistence(_catalog);
    }

    static PersistenceCatalog CreateCatalog(ITypeMapper typeMapper)
        => PersistenceCatalog.Create(
            c => {
                var map    = AccountEventMap.Create();
                var limits = EventMap.Create(m => m.Map<LimitChanged>("account-limits.changed.v1"));

                c.Store()
                    .Stream<AccountId>("Account", map, s => s.For<AccountState>())
                    .Stream<AccountLimitsId>("AccountLimits", limits, s => s.For<AccountLimitsState>());
                c.Store(Retail).Stream<AccountId>("Account", map, s => s.For<AccountState>());
                c.Store(Business).Stream<AccountId>("Ledger", map, s => s.For<AccountState>());
                c.Store(Archive);
            },
            typeMapper
        );

    // Behavior

    [Test]
    public async Task ShouldShareStreamBetweenServices(CancellationToken cancellationToken) {
        var aggregate  = CreateService(ServiceType.Aggregate, _store);
        var functional = CreateService(ServiceType.Functional, _store);

        await Assert.That((await HandleOk(aggregate, 10, cancellationToken)).State.Balance).IsEqualTo(new Money(10));
        await Assert.That((await HandleOk(functional, 5, cancellationToken)).State.Balance).IsEqualTo(new Money(15));
        await Assert.That((await HandleOk(aggregate, 1, cancellationToken)).State.Balance).IsEqualTo(new Money(16));

        await AssertStored(_raw, Stream, cancellationToken, new DepositV2(10), new DepositV2(5), new DepositV2(1));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldHandleCommandFromReplayPoint(ServiceType type, CancellationToken cancellationToken) {
        var catalog = PersistenceCatalog.Create(
            c => c.Store().Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>(state => state.ReplayFrom<PeriodOpened>())),
            _typeMapper
        );
        object[] seed = [new DepositV2(10), new DepositV2(15), new PeriodOpened(25), new DepositV2(5)];
        await Seed(_raw, Stream, cancellationToken, seed);

        object[]? history = null;

        var result = await HandleOk(CreateService(type, _raw.WithPersistence(catalog), new() { OnHistory = x => history = x }), 7, cancellationToken);

        await Assert.That(result.State.Balance).IsEqualTo(new Money(37));
        await Assert.That(result.Changes.Select(x => x.Event).SequenceEqual([new Deposited(new(7))])).IsTrue();
        await Assert.That(history!.SequenceEqual([new PeriodOpened(25), new Deposited(new(5))])).IsTrue();
        await AssertStored(_raw, Stream, cancellationToken, [.. seed, new DepositV2(7)]);

        var stored = await _raw.ReadStream(Stream, StreamReadPosition.Start, cancellationToken: cancellationToken);
        await Assert.That(stored[^1].Revision).IsEqualTo(4);
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldReturnDomainEvents(ServiceType type, CancellationToken cancellationToken) {
        var result = await HandleOk(CreateService(type, _store), 10, cancellationToken);

        // A deferred lookup would find this name
        _typeMapper.AddType<Deposited>("late-name");

        await Assert.That(result.Changes.ToArray()).IsEquivalentTo([new Change(new Deposited(new(10)), "Deposited")]);
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRouteToResolvedStore(ServiceType type, CancellationToken cancellationToken) {
        var retail   = new RecordingStore();
        var business = new RecordingStore();
        var calls    = 0;

        var service = CreateService(type, _store, new() { ResolveStore = Resolve });

        await HandleOk(service, 10, cancellationToken);
        await Assert.That(calls).IsEqualTo(1);
        await HandleOk(service, 1000, cancellationToken);
        await Assert.That(calls).IsEqualTo(2);

        await Assert.That(_raw.Reads + _raw.Writes).IsEqualTo(0);
        await AssertStored(retail, Stream, cancellationToken, new DepositV2(10));
        await AssertStored(business, new("Ledger-42"), cancellationToken, new DepositV2(1000));

        return;

        IEventStore Resolve(Deposit cmd) {
            calls++;

            return cmd.Amount < 100 ? retail.WithPersistence(_catalog, Retail) : business.WithPersistence(_catalog, Business);
        }
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldUseResolvedReaderAndWriter(ServiceType type, CancellationToken cancellationToken) {
        var hot     = new RecordingStore();
        var archive = new RecordingStore();
        // The first event is only in the archive
        await Seed(archive, Stream, cancellationToken, new DepositV1(1250));
        await Seed(hot, Stream, cancellationToken, new DepositV1(1250), new DepositV2(2));
        await hot.TruncateStream(Stream, new(1), new(1), cancellationToken);

        var service = CreateService(
            type,
            _store,
            new() {
                ResolveReader = _ => new TieredEventReader(hot, archive).WithPersistence(_catalog, Retail),
                ResolveWriter = _ => ((IEventWriter)hot).WithPersistence(_catalog, Retail),
            }
        );

        var result = await HandleOk(service, 5, cancellationToken);

        await Assert.That(result.State.Balance).IsEqualTo(new Money(19.5m));
        await Assert.That(_raw.Reads + _raw.Writes).IsEqualTo(0);
        await AssertStored(hot, Stream, cancellationToken, new DepositV2(2), new DepositV2(5));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldGetIdAsynchronously(ServiceType type, CancellationToken cancellationToken) {
        await HandleOk(CreateService(type, _store, new() { GetIdAsync = true }), 10, cancellationToken);

        await AssertStored(_raw, Stream, cancellationToken, new DepositV2(10));
    }

    [Test]
    [Arguments(ServiceType.Aggregate, false)]
    [Arguments(ServiceType.Aggregate, true)]
    [Arguments(ServiceType.Functional, false)]
    [Arguments(ServiceType.Functional, true)]
    public async Task ShouldSetStateId(ServiceType type, bool getIdAsync, CancellationToken cancellationToken) {
        AccountLimitsId id = new("42");

        // The missing stream goes first, then each state gets the stream it needs
        foreach (var expectedState in new[] { ExpectedState.Any, ExpectedState.Existing, ExpectedState.New }) {
            var raw   = expectedState == ExpectedState.New ? new() : _raw;
            var store = raw.WithPersistence(_catalog);

            AccountLimitsId? seen = null;

            ICommandService<AccountLimitsState> service = type == ServiceType.Aggregate
                ? new AggregateLimitsService(store, expectedState, getIdAsync, x => seen = x)
                : new FunctionalLimitsService(store, expectedState, getIdAsync, x => seen = x);

            var result = await service.Handle(new ChangeLimit("42", 100), cancellationToken);
            result.ThrowIfError();

            await Assert.That(seen).IsEqualTo(id);
            await Assert.That(result.Get()!.State.Id).IsEqualTo(id);
        }

        await AssertStored(_raw, new("AccountLimits-42"), cancellationToken, new LimitChanged(100), new LimitChanged(100));
    }

    [Test]
    public async Task ShouldUsePhysicalNameWithProfile(CancellationToken cancellationToken) {
        StreamName stream = new("Legacy-42");
        await Seed(_raw, stream, cancellationToken, new DepositV1(1250));

        var result = await HandleOk(new FunctionalAccountService(_store, _store, new() { GetStream = _ => stream }), 5, cancellationToken);

        await Assert.That(result.State.Balance).IsEqualTo(new Money(17.5m));
        await AssertStored(_raw, stream, cancellationToken, new DepositV1(1250), new DepositV2(5));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldReturnConcurrencyError(ServiceType type, CancellationToken cancellationToken) {
        _raw.AppendFailure = new OptimisticConcurrencyException(new StreamName("test"), null);

        var exception = await HandleError<OptimisticConcurrencyException>(CreateService(type, _store), cancellationToken);

        await Assert.That(exception).IsSameReferenceAs(_raw.AppendFailure);
    }

    // Rejections

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectStoreWithoutDeclaration(ServiceType type, CancellationToken cancellationToken)
        => await AssertRejectedBeforeAccess(
            type,
            new() { ResolveStore = _ => _raw.WithPersistence(_catalog, Archive) },
            "has no stream declaration in store 'archive'",
            cancellationToken
        );

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectUnboundTieredReader(ServiceType type, CancellationToken cancellationToken)
        => await AssertRejectedBeforeAccess(
            type,
            new() { ResolveReader = _ => new TieredEventReader(_raw, _raw), ResolveWriter = _ => _store },
            "Event reader TieredEventReader is not bound",
            cancellationToken
        );

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectMissingEndpoint(ServiceType type, CancellationToken cancellationToken) {
        await AssertRejectedBeforeAccess(
            type,
            new() { ResolveReader = _ => null!, ResolveWriter = _ => _store },
            "resolved no event reader",
            cancellationToken
        );
        await AssertRejectedBeforeAccess(
            type,
            new() { ResolveReader = _ => _store, ResolveWriter = _ => null! },
            "resolved no event writer",
            cancellationToken
        );
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectUnboundWrapperOfBoundStore(ServiceType type, CancellationToken cancellationToken) {
        const string reason = "Bind the outermost wrapper using WithPersistence";

        IEventStore wrapper = new TieredEventStore(_store, _raw);

        await Assert.That(() => CreateService(type, wrapper)).Throws<PersistenceConfigurationException>().WithMessageContaining(reason);
        await AssertRejectedBeforeAccess(type, new() { ResolveStore = _ => wrapper }, reason, cancellationToken);

        // The service has no catalog
        var service   = CreateService(type, null, new() { ResolveStore = _ => wrapper });
        var exception = await HandleThrows<PersistenceConfigurationException>(service, cancellationToken);
        await Assert.That(exception.Message).Contains(reason);
        await AssertNotAccessed();
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectWriterOfAnotherStore(ServiceType type, CancellationToken cancellationToken)
        => await AssertRejectedBeforeAccess(
            type,
            new() { ResolveReader = _ => _raw.WithPersistence(_catalog, Retail), ResolveWriter = _ => _raw.WithPersistence(_catalog, Business) },
            "Event reader is bound to store 'retail' and event writer is bound to store 'business'",
            cancellationToken
        );

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectStoreOfAnotherCatalog(ServiceType type, CancellationToken cancellationToken) {
        var other = CreateCatalog(new TypeMapper());

        await AssertRejectedBeforeAccess(
            type,
            new() { ResolveStore = _ => _raw.WithPersistence(other) },
            "of another persistence catalog",
            cancellationToken
        );
    }

    [Test]
    public async Task ShouldRequireCatalogForFunctionalId(CancellationToken cancellationToken) {
        foreach (var expectedState in AllStates) {
            var service   = new FunctionalAccountService(_raw, _raw, new() { ExpectedState = expectedState });
            var exception = await HandleThrows<PersistenceConfigurationException>(service, cancellationToken);

            await Assert.That(exception.Message).Contains("there is no persistence catalog");
            await AssertNotAccessed();
        }
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectAmendedFacts(ServiceType type, CancellationToken cancellationToken) {
        await AssertRejected(new() { AmendAppend = (append, _) => append with { Events = [] } }, "changed the number of events from 1 to 0");
        await AssertRejected(
            new() { AmendAppend = (append, _) => append with { Events = [append.Events[0] with { Data = new Deposited(new(20)) }] } },
            "changed Eventuous.Sut.Domain.Accounts.Deposited at index 0"
        );
        await AssertRejected(
            new() { AmendAppend = (append, _) => append with { StreamName = new("Account-43") } },
            "changed the stream to Account-43"
        );
        await AssertRejected(
            new() { AmendEvent = (evt, _) => evt with { Payload = new Deposited(new(20)) } },
            "changed Eventuous.Sut.Domain.Accounts.Deposited at index 0"
        );

        return;

        async Task AssertRejected(ServiceOptions options, string reason) {
            var exception = await HandleThrows<InvalidOperationException>(CreateService(type, _store, options), cancellationToken);

            await Assert.That(exception.Message).Contains(reason);
            await Assert.That(_raw.Writes).IsEqualTo(0);
        }
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectStoredContractFromHandler(ServiceType type, CancellationToken cancellationToken) {
        await Seed(_raw, Stream, cancellationToken, new DepositV2(1));
        var writes = _raw.Writes;

        foreach (var contract in new object[] { new DepositV2(10), new DepositV1(1000) }) {
            var exception = await HandleThrows<EventMappingException>(CreateService(type, _store, new() { Event = contract }), cancellationToken);

            await Assert.That(exception.Message).Contains($"emit {typeof(Deposited).FullName} instead");
        }

        await Assert.That(_raw.Writes).IsEqualTo(writes);
        await AssertStored(_raw, Stream, cancellationToken, new DepositV2(1));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldKeepAmendedMetadata(ServiceType type, CancellationToken cancellationToken) {
        var service = CreateService(
            type,
            _store,
            new() {
                AmendAppend       = (append, _) => append with { Events = [append.Events[0] with { Metadata = new Metadata().With("order", "append") }] },
                AmendEvent        = (evt, _) => evt with { Metadata = AddStep(evt, "handler") },
                ServiceAmendEvent = evt => evt with { Metadata = AddStep(evt, "service") },
            }
        );

        await HandleOk(service, 10, cancellationToken);

        var stored = await _raw.ReadStream(Stream, StreamReadPosition.Start, cancellationToken: cancellationToken);
        await Assert.That(stored.Length).IsEqualTo(1);
        await Assert.That(stored[0].Payload).IsEqualTo(new DepositV2(10));
        await Assert.That(stored[0].Metadata["order"]).IsEqualTo("append,handler,service");

        return;

        static Metadata AddStep(NewStreamEvent evt, string step) => new Metadata().With("order", $"{evt.Metadata["order"]},{step}");
    }

    // Binding

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldCaptureCatalogFromBoundStore(ServiceType type, CancellationToken cancellationToken) {
        // Without the captured catalog, unbound endpoints would use legacy names
        await AssertRejectedBeforeAccess(type, new() { ResolveStore = _ => _raw }, "Event reader RecordingStore is not bound", cancellationToken);
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldUseSuppliedCatalogWithResolvers(ServiceType type, CancellationToken cancellationToken) {
        var bound   = CreateService(type, null, new() { Catalog = _catalog, ResolveStore = _ => _store });
        var unbound = CreateService(type, null, new() { Catalog = _catalog, ResolveStore = _ => _raw });

        var exception = await HandleThrows<PersistenceConfigurationException>(unbound, cancellationToken);
        await Assert.That(exception.Message).Contains("Event reader RecordingStore is not bound");
        await AssertNotAccessed();

        await HandleOk(bound, 10, cancellationToken);
        await AssertStored(_raw, Stream, cancellationToken, new DepositV2(10));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectDifferentCatalog(ServiceType type, CancellationToken cancellationToken) {
        var service = CreateService(type, _store);
        var aware   = (IPersistenceAware)service;

        aware.Bind(_catalog);

        await Assert.That(() => aware.Bind(CreateCatalog(new TypeMapper())))
            .Throws<PersistenceConfigurationException>()
            .WithMessageContaining("already uses another persistence catalog");

        // The first catalog is still in use
        await HandleOk(service, 10, cancellationToken);
        await AssertStored(_raw, Stream, cancellationToken, new DepositV2(10));
    }

    [Test]
    public async Task ShouldRejectLegacyMap() {
        var map = new StreamNameMap();
        map.Register<AccountId>(id => new($"Legacy-{id.Value}"));

        var service = new AggregateAccountService(_raw, _raw, new() { StreamNameMap = map });

        await Assert.That(() => ((IPersistenceAware)service).Bind(_catalog))
            .Throws<PersistenceConfigurationException>()
            .WithMessageContaining("has both a stream declaration and a rule in StreamNameMap");
        await Assert.That(() => new AggregateAccountService(_store, _store, new() { StreamNameMap = map }))
            .Throws<PersistenceConfigurationException>()
            .WithMessageContaining("has both a stream declaration and a rule in StreamNameMap");
    }

    [Test]
    public async Task ShouldKeepLegacyNamesWithoutCatalog(CancellationToken cancellationToken) {
        await HandleOk(new AggregateAccountService(_raw, _raw, new()), 10, cancellationToken);

        await AssertStored(_raw, new("BankAccount-42"), cancellationToken, new Deposited(new(10)));
    }

    [Test]
    public async Task ShouldNotKeepCatalogOfResolvedStore(CancellationToken cancellationToken) {
        var service = new AggregateAccountService(_raw, _raw, new() { ResolveStore = cmd => cmd.Amount < 100 ? _store : _raw });

        await HandleOk(service, 10, cancellationToken);
        await HandleOk(service, 1000, cancellationToken);

        await AssertStored(_raw, Stream, cancellationToken, new DepositV2(10));
        await AssertStored(_raw, new("BankAccount-42"), cancellationToken, new Deposited(new(1000)));
    }

    // Helpers

    ICommandService<AccountState> CreateService(ServiceType type, IEventStore? store, ServiceOptions? options = null) {
        options = (options ?? new()) with { TypeMapper = _typeMapper };

        return type == ServiceType.Aggregate
            ? new AggregateAccountService(store, store, options)
            : new FunctionalAccountService(store, store, options);
    }

    static async Task<Result<AccountState>.Ok> HandleOk(ICommandService<AccountState> service, decimal amount, CancellationToken cancellationToken) {
        var result = await service.Handle(new Deposit("42", amount), cancellationToken);
        result.ThrowIfError();

        return result.Get()!;
    }

    static async Task<TException> HandleError<TException>(ICommandService<AccountState> service, CancellationToken cancellationToken)
        where TException : Exception {
        var result = await service.Handle(new Deposit("42", 10), cancellationToken);

        return (await Assert.That(result.Exception).IsTypeOf<TException>())!;
    }

    static async Task<TException> HandleThrows<TException>(ICommandService<AccountState> service, CancellationToken cancellationToken)
        where TException : Exception
        => (await Assert.That(() => service.Handle(new Deposit("42", 10), cancellationToken)!).ThrowsExactly<TException>())!;

    async Task AssertRejectedBeforeAccess(ServiceType type, ServiceOptions options, string reason, CancellationToken cancellationToken) {
        foreach (var expectedState in AllStates) {
            var service   = CreateService(type, _store, options with { ExpectedState = expectedState });
            var exception = await HandleThrows<PersistenceConfigurationException>(service, cancellationToken);

            await Assert.That(exception.Message).Contains(reason);
            await AssertNotAccessed();
        }
    }

    async Task AssertNotAccessed() {
        await Assert.That(_raw.Reads).IsEqualTo(0);
        await Assert.That(_raw.Writes).IsEqualTo(0);
    }

    static async Task AssertStored(IEventReader store, StreamName stream, CancellationToken cancellationToken, params object[] expected) {
        var events = await store.ReadStream(stream, StreamReadPosition.Start, cancellationToken: cancellationToken);

        await Assert.That(events.Select(x => x.Payload!).SequenceEqual(expected)).IsTrue();
    }

    static Task Seed(IEventWriter store, StreamName stream, CancellationToken cancellationToken, params object[] payloads)
        => store.AppendEvents(
            stream,
            ExpectedStreamVersion.NoStream,
            [.. payloads.Select(x => new NewStreamEvent(Guid.NewGuid(), x, new()))],
            cancellationToken
        );

    public enum ServiceType { Aggregate, Functional }

    record Deposit(string AccountId, decimal Amount);

    record ServiceOptions {
        public ExpectedState                ExpectedState     { get; init; } = ExpectedState.Any;
        public bool                         GetIdAsync        { get; init; }
        public object?                      Event             { get; init; }
        public Func<Deposit, StreamName>?   GetStream         { get; init; }
        public Func<Deposit, IEventStore>?  ResolveStore      { get; init; }
        public Func<Deposit, IEventReader>? ResolveReader     { get; init; }
        public Func<Deposit, IEventWriter>? ResolveWriter     { get; init; }
        public AmendAppend<Deposit>?        AmendAppend       { get; init; }
        public AmendEvent<Deposit>?         AmendEvent        { get; init; }
        public AmendEvent?                  ServiceAmendEvent { get; init; }
        public PersistenceCatalog?          Catalog           { get; init; }
        public StreamNameMap?               StreamNameMap     { get; init; }
        public Action<object[]>?            OnHistory         { get; init; }
        public ITypeMapper?                 TypeMapper        { get; init; }
    }

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));

        public void Emit(object evt) => Apply(evt);
    }

    class AggregateAccountService : CommandService<BankAccount, AccountState, AccountId> {
        public AggregateAccountService(IEventReader? reader, IEventWriter? writer, ServiceOptions options)
            : base(reader, writer, streamNameMap: options.StreamNameMap, typeMap: options.TypeMapper, amendEvent: options.ServiceAmendEvent) {
            if (options.Catalog != null) UsePersistence(options.Catalog);

            var identity = On<Deposit>().InState(options.ExpectedState);

            var builder = options.GetIdAsync
                ? identity.GetIdAsync((cmd, _) => ValueTask.FromResult(new AccountId(cmd.AccountId)))
                : identity.GetId(cmd => new(cmd.AccountId));

            if (options.AmendEvent != null) builder.AmendEvent(options.AmendEvent);
            if (options.ResolveStore != null) builder.ResolveStore(options.ResolveStore);
            if (options.ResolveReader != null) builder.ResolveReader(options.ResolveReader);
            if (options.ResolveWriter != null) builder.ResolveWriter(options.ResolveWriter);

            var handler = builder.Act((account, cmd) => {
                    options.OnHistory?.Invoke([.. account.Original]);

                    if (options.Event != null) account.Emit(options.Event);
                    else account.Deposit(cmd.Amount);
                }
            );

            if (options.AmendAppend != null) handler.AmendAppend(options.AmendAppend);
        }
    }

    class FunctionalAccountService : CommandService<AccountState> {
        public FunctionalAccountService(IEventReader? reader, IEventWriter? writer, ServiceOptions options)
            : base(reader!, writer!, options.TypeMapper, options.ServiceAmendEvent) {
            if (options.Catalog != null) UsePersistence(options.Catalog);

            var stream = On<Deposit>().InState(options.ExpectedState);

            var builder = options.GetStream != null
                ? stream.GetStream(options.GetStream)
                : options.GetIdAsync
                    ? stream.GetIdAsync((cmd, _) => ValueTask.FromResult(new AccountId(cmd.AccountId)))
                    : stream.GetId(cmd => new AccountId(cmd.AccountId));

            if (options.AmendEvent != null) builder.AmendEvent(options.AmendEvent);
            if (options.ResolveStore != null) builder.ResolveStore(options.ResolveStore);
            if (options.ResolveReader != null) builder.ResolveReader(options.ResolveReader);
            if (options.ResolveWriter != null) builder.ResolveWriter(options.ResolveWriter);

            var handler = builder.Act((_, history, cmd) => {
                    options.OnHistory?.Invoke([.. history]);

                    return [options.Event ?? new Deposited(new(cmd.Amount))];
                }
            );

            if (options.AmendAppend != null) handler.AmendAppend(options.AmendAppend);
        }
    }

    record AccountLimitsId(string Value) : Id(Value);

    record LimitChanged(decimal Limit);

    record AccountLimitsState : State<AccountLimitsState, AccountLimitsId> {
        // ReSharper disable once UnusedAutoPropertyAccessor.Local
        public decimal Limit { get; init; }

        public AccountLimitsState() => On<LimitChanged>((s, e) => s with { Limit = e.Limit });
    }

    record ChangeLimit(string AccountId, decimal Limit);

    class AccountLimits : Aggregate<AccountLimitsState> {
        public void Change(decimal limit) => Apply(new LimitChanged(limit));
    }

    class AggregateLimitsService : CommandService<AccountLimits, AccountLimitsState, AccountLimitsId> {
        public AggregateLimitsService(IEventStore store, ExpectedState expectedState, bool getIdAsync, Action<AccountLimitsId> onHandle) : base(store) {
            var identity = On<ChangeLimit>().InState(expectedState);

            var builder = getIdAsync
                ? identity.GetIdAsync((cmd, _) => ValueTask.FromResult(new AccountLimitsId(cmd.AccountId)))
                : identity.GetId(cmd => new(cmd.AccountId));

            builder.Act((limits, cmd) => {
                    onHandle(limits.State.Id);
                    limits.Change(cmd.Limit);
                }
            );
        }
    }

    class FunctionalLimitsService : CommandService<AccountLimitsState> {
        public FunctionalLimitsService(IEventStore store, ExpectedState expectedState, bool getIdAsync, Action<AccountLimitsId> onHandle) : base(store) {
            var stream = On<ChangeLimit>().InState(expectedState);

            var builder = getIdAsync
                ? stream.GetIdAsync((cmd, _) => ValueTask.FromResult(new AccountLimitsId(cmd.AccountId)))
                : stream.GetId(cmd => new AccountLimitsId(cmd.AccountId));

            builder.Act((state, _, cmd) => {
                    onHandle(state.Id);

                    return [new LimitChanged(cmd.Limit)];
                }
            );
        }
    }

    // Counts the calls made through the interfaces
    internal class RecordingStore : InMemoryEventStore, IEventStore {
        public int        Reads         { get; private set; }
        public int        Writes        { get; private set; }
        public Exception? AppendFailure { get; set; }

        public List<NewStreamEvent> Appended { get; } = [];

        IAsyncEnumerable<StreamEvent> IEventReader.ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
            Reads++;

            return ReadEvents(stream, start, count, cancellationToken);
        }

        IAsyncEnumerable<StreamEvent> IEventReader.ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
            Reads++;

            return ReadEventsBackwards(stream, start, count, cancellationToken);
        }

        Task<AppendEventsResult> IEventWriter.AppendEvents(
                StreamName                          stream,
                ExpectedStreamVersion               expectedVersion,
                IReadOnlyCollection<NewStreamEvent> events,
                CancellationToken                   cancellationToken
            ) {
            Writes++;
            Appended.AddRange(events);

            return AppendFailure == null
                ? AppendEvents(stream, expectedVersion, events, cancellationToken)
                : Task.FromException<AppendEventsResult>(AppendFailure);
        }

        Task<AppendEventsResult[]> IEventWriter.AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken) {
            Writes++;

            return AppendEvents(appends, cancellationToken);
        }
    }
}
