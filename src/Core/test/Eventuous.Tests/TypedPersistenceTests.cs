// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;

namespace Eventuous.Tests;

public class TypedPersistenceTests {
    static readonly AccountId  Id     = new("42");
    static readonly StreamName Stream = new("Account-42");

    static readonly EventMap LimitsMap = EventMap.Create(m => m.Map<LimitChanged>("account-limits.changed.v1"));

    static readonly PersistenceCatalog Catalog = PersistenceCatalog.Create(
        c => c.Store()
            .Stream<AccountId>("Account", AccountEventMap.Create(), s => s.For<AccountState>().For<FraudDetectionState>())
            .Stream<AccountLimitsId>("AccountLimits", LimitsMap, s => s.For<AccountLimitsState>()),
        new TypeMapper()
    );

    // The state store requires a serializer, but doesn't use it
    static readonly IEventSerializer Serializer = new DefaultEventSerializer(new(), new TypeMapper());

    readonly RecordingStore _raw = new();
    readonly IEventStore    _store;

    public TypedPersistenceTests() => _store = _raw.WithPersistence(Catalog);

    [Test]
    public async Task ShouldStoreContractAndLoadDomainEvents(CancellationToken cancellationToken) {
        await _store.StoreAggregate<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken: cancellationToken);

        await Assert.That(await ReadPayloads(Stream, cancellationToken)).IsEquivalentTo(new object[] { new DepositV2(10m) });

        var byId      = await _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken);
        var byName    = await _store.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken);
        var stateById = await _store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken);
        var stateMap  = await _store.LoadState<AccountState, AccountId>(new StreamNameMap(), Id, cancellationToken: cancellationToken);
        var state     = await _store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(byId.State.Balance).IsEqualTo(new Money(10));
        await Assert.That(byName.State.Balance).IsEqualTo(new Money(10));
        await Assert.That(stateById.State.Balance).IsEqualTo(new Money(10));
        await Assert.That(stateById.StreamName).IsEqualTo(Stream);
        await Assert.That(stateMap.State.Balance).IsEqualTo(new Money(10));
        await Assert.That(state.State.Balance).IsEqualTo(new Money(10));
    }

    [Test]
    public async Task ShouldStoreContractByStreamName(CancellationToken cancellationToken) {
        StreamName stream = new("Legacy-42");

        await _store.StoreAggregate<BankAccount, AccountState>(stream, Deposit(10), cancellationToken: cancellationToken);

        await Assert.That(await ReadPayloads(stream, cancellationToken)).IsEquivalentTo(new object[] { new DepositV2(10m) });
    }

    [Test]
    public async Task ShouldStoreUsingIdFromState(CancellationToken cancellationToken) {
        await Seed(new("AccountLimits-42"), cancellationToken, new LimitChanged(100));
        var limits = await _store.LoadAggregate<LimitsAggregate, AccountLimitsState, AccountLimitsId>(new("42"), cancellationToken: cancellationToken);

        limits.Change(200);
        await _store.StoreAggregate<LimitsAggregate, AccountLimitsState, AccountLimitsId>(limits, cancellationToken: cancellationToken);

        var payloads = await ReadPayloads(new("AccountLimits-42"), cancellationToken);
        await Assert.That(payloads.SequenceEqual([new LimitChanged(100), new LimitChanged(200)])).IsTrue();
    }

    [Test]
    public async Task ShouldAppendToLoadedAggregate(CancellationToken cancellationToken) {
        await Seed(Stream, cancellationToken, new DepositV1(1250));
        var account = await _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken);

        account.Deposit(5);
        var result = await _store.StoreAggregate<BankAccount, AccountState, AccountId>(account, Id, cancellationToken: cancellationToken);

        await Assert.That(result.NextExpectedVersion).IsEqualTo(1);
        var payloads = await ReadPayloads(Stream, cancellationToken);
        await Assert.That(payloads.SequenceEqual([new DepositV1(1250), new DepositV2(5m)])).IsTrue();
    }

    [Test]
    public async Task ShouldUpcastStoredContracts(CancellationToken cancellationToken) {
        await Seed(Stream, cancellationToken, new DepositV1(1250), new DepositV2(5m));

        object[] expected = [new Deposited(new(12.5m)), new Deposited(new(5m))];

        var account = await _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken);
        var state   = await _store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken);

        await Assert.That(account.State.Balance).IsEqualTo(new Money(17.5m));
        await Assert.That(account.OriginalVersion).IsEqualTo(1);
        await Assert.That(account.Original.SequenceEqual(expected)).IsTrue();
        await Assert.That(state.State.Balance).IsEqualTo(new Money(17.5m));
        await Assert.That(state.StreamVersion).IsEqualTo(new ExpectedStreamVersion(1));
        await Assert.That(state.Events.SequenceEqual(expected)).IsTrue();
    }

    [Test]
    public async Task ShouldLoadDifferentStatesFromOneStream(CancellationToken cancellationToken) {
        await Seed(Stream, cancellationToken, new DepositV2(10), new DepositV2(15), new PeriodOpened(25), new DepositV2(5));

        var account = await _store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken);
        var fraud   = await _store.LoadState<FraudDetectionState, AccountId>(Id, cancellationToken: cancellationToken);

        await Assert.That(account.State.Balance).IsEqualTo(new Money(30));
        await Assert.That(fraud.State.DepositCount).IsEqualTo(3);
        await Assert.That(account.StreamVersion).IsEqualTo(new ExpectedStreamVersion(3));
        await Assert.That(fraud.StreamVersion).IsEqualTo(account.StreamVersion);
    }

    [Test]
    public async Task ShouldRejectUndecodableEvent(CancellationToken cancellationToken) {
        await Seed(Stream, cancellationToken, new DepositV2(10), null, new DepositV2(5));

        await AssertRejected(() => _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken));
        await AssertRejected(() => _store.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken));
        await AssertRejected(() => _store.LoadState<AccountState>(Stream, failIfNotFound: false, cancellationToken: cancellationToken));

        return;

        static async Task AssertRejected(Func<Task> load) {
            var exception = await Assert.That(load).Throws<InvalidOperationException>();

            await Assert.That(exception!.Message).Contains("Account-42");
            await Assert.That(exception.Message).Contains("revision 1");
        }
    }

    [Test]
    public async Task ShouldSkipUndecodableEventWithoutProfile(CancellationToken cancellationToken) {
        await Seed(Stream, cancellationToken, new Deposited(new(10)), null, new Deposited(new(5)));

        var account = await _raw.LoadAggregate<BankAccount, AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(account.State.Balance).IsEqualTo(new Money(15));
        await Assert.That(account.Original.Length).IsEqualTo(2);
        await Assert.That(account.OriginalVersion).IsEqualTo(2);
    }

    [Test]
    public async Task ShouldKeepLegacyBehaviorWithoutCatalog(CancellationToken cancellationToken) {
        await _raw.StoreAggregate<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken: cancellationToken);

        await Assert.That(await ReadPayloads(new("BankAccount-42"), cancellationToken)).IsEquivalentTo(new object[] { new Deposited(new(10)) });

        var account = await _raw.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken);
        await Assert.That(account.State.Balance).IsEqualTo(new Money(10));
    }

    [Test]
    public async Task ShouldKeepAmendedMetadata(CancellationToken cancellationToken) {
        var id = Guid.NewGuid();

        await _store.StoreAggregate<BankAccount, AccountState, AccountId>(
            Deposit(10),
            Id,
            amendEvent: evt => evt with { Id = id, Metadata = new Metadata().With("tenant", "eu") },
            cancellationToken: cancellationToken
        );

        var stored = await _raw.ReadStream(Stream, StreamReadPosition.Start, cancellationToken: cancellationToken);
        await Assert.That(stored.Length).IsEqualTo(1);
        await Assert.That(stored[0].Id).IsEqualTo(id);
        await Assert.That(stored[0].Payload).IsEqualTo(new DepositV2(10));
        await Assert.That(stored[0].Metadata["tenant"]).IsEqualTo("eu");
    }

    [Test]
    public async Task ShouldRejectAmendedPayload(CancellationToken cancellationToken) {
        await AssertRejected(new Deposited(new(20)));
        // The stored contract isn't the domain event
        await AssertRejected(new DepositV2(10));
        await AssertRejected(null);

        return;

        async Task AssertRejected(object? payload) {
            var exception = await AssertThrows<InvalidOperationException>(
                () => _store.StoreAggregate<BankAccount, AccountState, AccountId>(
                    Deposit(10),
                    Id,
                    amendEvent: evt => evt with { Payload = payload },
                    cancellationToken: cancellationToken
                )
            );

            await Assert.That(exception.Message).Contains("Account-42");
            await Assert.That(_raw.Writes).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ShouldStoreAmendedPayloadWithoutProfile(CancellationToken cancellationToken) {
        await _raw.StoreAggregate<BankAccount, AccountState>(
            Stream,
            Deposit(10),
            evt => evt with { Payload = new Deposited(new(20)) },
            cancellationToken
        );

        await Assert.That(await ReadPayloads(Stream, cancellationToken)).IsEquivalentTo(new object[] { new Deposited(new(20)) });
    }

    [Test]
    public async Task ShouldRejectChangedAppend(CancellationToken cancellationToken) {
        Deposited first  = new(new(10));
        Deposited second = new(new(5));

        await AssertRejected(Stream);
        await AssertRejected(Stream, first);
        await AssertRejected(Stream, second, first);
        await AssertRejected(Stream, first, second, second);
        await AssertRejected(new("Account-43"), first, second);

        return;

        async Task AssertRejected(StreamName stream, params object[] payloads) {
            await AssertThrows<InvalidOperationException>(
                () => TypedPersistence.Commit(
                    _store,
                    Target(),
                    stream,
                    ExpectedStreamVersion.NoStream,
                    [first, second],
                    Envelopes(payloads),
                    cancellationToken
                )
            );
            await Assert.That(_raw.Writes).IsEqualTo(0);
        }
    }

    [Test]
    public async Task ShouldAppendChangedEventsWithoutProfile(CancellationToken cancellationToken) {
        StreamName other = new("Other-42");

        await TypedPersistence.Commit(
            _raw,
            new(Stream, null),
            other,
            ExpectedStreamVersion.NoStream,
            [new Deposited(new(10))],
            Envelopes(new DayClosed(), new DayClosed()),
            cancellationToken
        );

        await Assert.That(await ReadPayloads(other, cancellationToken)).IsEquivalentTo(new object[] { new DayClosed(), new DayClosed() });
    }

    [Test]
    public async Task ShouldNotWriteWithoutEvents(CancellationToken cancellationToken) {
        var result = await _store.StoreAggregate<BankAccount, AccountState, AccountId>(new(), Id, cancellationToken: cancellationToken);

        var dropped = await TypedPersistence.Commit(
            _raw,
            new(Stream, null),
            Stream,
            ExpectedStreamVersion.NoStream,
            [new Deposited(new(10))],
            [],
            cancellationToken
        );

        await Assert.That(result).IsSameReferenceAs(AppendEventsResult.NoOp);
        await Assert.That(dropped).IsSameReferenceAs(AppendEventsResult.NoOp);
        await Assert.That(_raw.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task ShouldNotWriteWhenConversionFails(CancellationToken cancellationToken) {
        var map     = EventMap.Create(m => m.Read<DepositV1, Deposited>("v1", e => new(new(e.Cents / 100m))));
        var catalog = PersistenceCatalog.Create(c => c.Store().Stream<AccountId>("Account", map, s => s.For<FraudDetectionState>()), new TypeMapper());
        var target  = StreamResolver.ForDeclaredId<FraudDetectionState, AccountId>(null, null, ((IEventWriter)_raw).WithPersistence(catalog), Id);
        var evt     = new Deposited(new(10));

        await AssertThrows<EventMappingException>(
            () => TypedPersistence.Commit(_raw, target, Stream, ExpectedStreamVersion.NoStream, [evt], Envelopes(evt), cancellationToken)
        );
        await Assert.That(_raw.Writes).IsEqualTo(0);
    }

    [Test]
    public async Task ShouldReportWrongVersion(CancellationToken cancellationToken) {
        var cause = new InvalidOperationException("Version conflict");
        _raw.AppendFailure = new OptimisticConcurrencyException(Stream, cause);

        var byId = await AssertThrows<OptimisticConcurrencyException>(
            () => _store.StoreAggregate<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken: cancellationToken)
        );
        var byName = await AssertThrows<OptimisticConcurrencyException<BankAccount, AccountState>>(
            () => _store.StoreAggregate<BankAccount, AccountState>(Stream, Deposit(10), cancellationToken: cancellationToken)
        );

        await Assert.That(byId.InnerException).IsSameReferenceAs(cause);
        await Assert.That(byName.InnerException).IsSameReferenceAs(cause);
    }

    [Test]
    public async Task ShouldKeepOtherAppendFailures(CancellationToken cancellationToken) {
        _raw.AppendFailure = new AppendToStreamException(Stream, new("Timeout"));

        var exception = await AssertThrows<AppendToStreamException>(
            () => _store.StoreAggregate<BankAccount, AccountState, AccountId>(Deposit(10), Id, cancellationToken: cancellationToken)
        );

        await Assert.That(exception).IsSameReferenceAs(_raw.AppendFailure);
    }

    [Test]
    public async Task ShouldLoadStateWithOwnStream(CancellationToken cancellationToken) {
        AccountLimitsId id     = new("42");
        StreamName      stream = new("AccountLimits-42");
        await Seed(stream, cancellationToken, new LimitChanged(100));

        var byName = await _store.LoadState<AccountLimitsState>(stream, cancellationToken: cancellationToken);
        var byId   = await _store.LoadState<AccountLimitsState, AccountLimitsId>(id, cancellationToken: cancellationToken);

        await Assert.That(byName.State.Limit).IsEqualTo(100);
        await Assert.That(byId.State.Limit).IsEqualTo(100);
        await Assert.That(byId.StreamName).IsEqualTo(stream);
        await Assert.That(byId.State.Id).IsEqualTo(id);
    }

    [Test]
    public async Task ShouldRejectWrongIdBeforeAccess(CancellationToken cancellationToken) {
        await AssertRejectedBeforeAccess(() => _store.LoadState<AccountLimitsState, AccountId>(Id, cancellationToken: cancellationToken));
        await AssertRejectedBeforeAccess(() => _store.LoadState<AccountLimitsState, AccountId>(new StreamNameMap(), Id, cancellationToken: cancellationToken));
        await AssertRejectedBeforeAccess(() => _store.LoadAggregate<LimitsAggregate, AccountLimitsState, AccountId>(Id, cancellationToken: cancellationToken));

        var limits = new LimitsAggregate();
        limits.Change(100);
        await AssertRejectedBeforeAccess(() => _store.StoreAggregate<LimitsAggregate, AccountLimitsState, AccountId>(limits, Id, cancellationToken: cancellationToken));
    }

    [Test]
    public async Task ShouldRejectLegacyMapBeforeAccess(CancellationToken cancellationToken) {
        var map = new StreamNameMap();
        map.Register<AccountId>(id => new($"Legacy-{id.Value}"));

        await AssertRejectedBeforeAccess(() => _store.LoadState<AccountState, AccountId>(map, Id, cancellationToken: cancellationToken));
        await AssertRejectedBeforeAccess(() => _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, map, cancellationToken: cancellationToken));
        await AssertRejectedBeforeAccess(() => _store.StoreAggregate<BankAccount, AccountState, AccountId>(Deposit(10), Id, map, cancellationToken: cancellationToken));
    }

    [Test]
    public async Task ShouldRequireDeclarationToLoadStateById(CancellationToken cancellationToken) {
        await AssertRejectedBeforeAccess(() => _raw.LoadState<AccountState, AccountId>(Id, cancellationToken: cancellationToken));
    }

    [Test]
    public async Task ShouldHandleMissingStream(CancellationToken cancellationToken) {
        AccountLimitsId id = new("42");

        var state   = await _store.LoadState<AccountLimitsState, AccountLimitsId>(id, failIfNotFound: false, cancellationToken: cancellationToken);
        var account = await _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, failIfNotFound: false, cancellationToken: cancellationToken);

        await Assert.That(state.StreamVersion).IsEqualTo(ExpectedStreamVersion.NoStream);
        await Assert.That(state.Events).IsEmpty();
        await Assert.That(state.State.Id).IsEqualTo(id);
        await Assert.That(account.OriginalVersion).IsEqualTo(-1);

        await AssertThrows<StreamNotFound>(
            () => _store.LoadState<AccountLimitsState, AccountLimitsId>(id, cancellationToken: cancellationToken)
        );
        await AssertThrows<AggregateNotFoundException<BankAccount, AccountState>>(
            () => _store.LoadAggregate<BankAccount, AccountState, AccountId>(Id, cancellationToken: cancellationToken)
        );
    }

#pragma warning disable CS0618 // Type or member is obsolete
    [Test]
    public async Task ShouldUseProfileInStateStore(CancellationToken cancellationToken) {
        await Seed(Stream, cancellationToken, new DepositV1(1250), new DepositV2(5m));

        var state = await new StateStore(_store, Serializer).LoadState<AccountState>(Stream, cancellationToken);

        await Assert.That(state.Balance).IsEqualTo(new Money(17.5m));
    }

    [Test]
    public async Task ShouldSkipUndecodableEventInStateStoreWithoutProfile(CancellationToken cancellationToken) {
        await Seed(Stream, cancellationToken, new Deposited(new(10)), null, new Deposited(new(5)));

        var state = await new StateStore(_raw, Serializer).LoadState<AccountState>(Stream, cancellationToken);

        await Assert.That(state.Balance).IsEqualTo(new Money(15));
    }

    [Test]
    public async Task ShouldFoldPagesAsTheyArriveInStateStore(CancellationToken cancellationToken) {
        // Number of store reads made before each event was converted
        List<int> reads = [];

        var map = EventMap.Create(m => {
                m.Map<PeriodOpened>("account.period-opened.v1");
                m.Map<BalanceBroughtForward>("account.balance.v1");

                m.Map<Deposited, DepositV2>(
                    "account.deposited.v2",
                    toStored: e => new(e.Amount.Value),
                    toDomain: e => {
                        reads.Add(_raw.Reads);

                        return new(new(e.Amount));
                    }
                );
            }
        );
        var catalog = PersistenceCatalog.Create(c => c.Store().Stream<AccountId>("Account", map, s => s.For<AccountState>()), new TypeMapper());
        await Seed(Stream, cancellationToken, [.. Enumerable.Repeat(new DepositV2(1m), 501)]);

        var state = await new StateStore(_raw.WithPersistence(catalog), Serializer).LoadState<AccountState>(Stream, cancellationToken);

        await Assert.That(state.Balance).IsEqualTo(new Money(501));
        await Assert.That(reads[0]).IsEqualTo(1);
        await Assert.That(reads[^1]).IsEqualTo(2);
    }
#pragma warning restore CS0618

    async Task AssertRejectedBeforeAccess(Func<Task> action) {
        await AssertThrows<PersistenceConfigurationException>(action);
        await Assert.That(_raw.Reads).IsEqualTo(0);
        await Assert.That(_raw.Writes).IsEqualTo(0);
    }

    static async Task<TException> AssertThrows<TException>(Func<Task> action) where TException : Exception
        => (await Assert.That(action).Throws<TException>())!;

    static BankAccount Deposit(decimal amount) {
        var account = new BankAccount();
        account.Deposit(amount);

        return account;
    }

    PersistenceTarget Target() => StreamResolver.ForDeclaredId<AccountState, AccountId>(null, _store, _store, Id);

    static NewStreamEvent[] Envelopes(params object?[] payloads) => [.. payloads.Select(x => new NewStreamEvent(Guid.NewGuid(), x, new()))];

    // Bypasses the counters
    Task Seed(StreamName stream, CancellationToken cancellationToken, params object?[] payloads)
        => _raw.Inner.AppendEvents(stream, ExpectedStreamVersion.NoStream, Envelopes(payloads), cancellationToken);

    async Task<object[]> ReadPayloads(StreamName stream, CancellationToken cancellationToken) {
        var events = await _raw.Inner.ReadStream(stream, StreamReadPosition.Start, cancellationToken: cancellationToken);

        return [.. events.Select(x => x.Payload!)];
    }

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }

    class LimitsAggregate : Aggregate<AccountLimitsState> {
        public void Change(decimal limit) => Apply(new LimitChanged(limit));
    }

    record AccountLimitsId(string Value) : Id(Value);

    record LimitChanged(decimal Limit);

    record AccountLimitsState : State<AccountLimitsState, AccountLimitsId> {
        public decimal Limit { get; private init; }

        public AccountLimitsState() => On<LimitChanged>((s, e) => s with { Limit = e.Limit });
    }

    class RecordingStore : IEventStore {
        public InMemoryEventStore Inner         { get; } = new();
        public int                Reads         { get; private set; }
        public int                Writes        { get; private set; }
        public Exception?         AppendFailure { get; set; }

        public IAsyncEnumerable<StreamEvent> ReadEvents(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
            Reads++;

            return Inner.ReadEvents(stream, start, count, cancellationToken);
        }

        public IAsyncEnumerable<StreamEvent> ReadEventsBackwards(StreamName stream, StreamReadPosition start, int count, CancellationToken cancellationToken) {
            Reads++;

            return Inner.ReadEventsBackwards(stream, start, count, cancellationToken);
        }

        public Task<AppendEventsResult> AppendEvents(
                StreamName                          stream,
                ExpectedStreamVersion               expectedVersion,
                IReadOnlyCollection<NewStreamEvent> events,
                CancellationToken                   cancellationToken
            ) {
            Writes++;

            return AppendFailure == null
                ? Inner.AppendEvents(stream, expectedVersion, events, cancellationToken)
                : Task.FromException<AppendEventsResult>(AppendFailure);
        }

        public Task<AppendEventsResult[]> AppendEvents(IReadOnlyCollection<NewStreamAppend> appends, CancellationToken cancellationToken) {
            Writes++;

            return Inner.AppendEvents(appends, cancellationToken);
        }

        public Task<bool> StreamExists(StreamName stream, CancellationToken cancellationToken) => Inner.StreamExists(stream, cancellationToken);

        public Task TruncateStream(
                StreamName             stream,
                StreamTruncatePosition truncatePosition,
                ExpectedStreamVersion  expectedVersion,
                CancellationToken      cancellationToken
            )
            => Inner.TruncateStream(stream, truncatePosition, expectedVersion, cancellationToken);

        public Task DeleteStream(StreamName stream, ExpectedStreamVersion expectedVersion, CancellationToken cancellationToken)
            => Inner.DeleteStream(stream, expectedVersion, cancellationToken);
    }
}
