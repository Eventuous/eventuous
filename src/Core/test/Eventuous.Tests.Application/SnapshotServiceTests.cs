// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using Eventuous.Persistence;
using Eventuous.Sut.App;
using Eventuous.Sut.Domain;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;
using Eventuous.TestHelpers.TUnit;
using Shouldly;
using static Eventuous.Tests.Application.DeclaredPersistenceTests;
using Money = Eventuous.Sut.Domain.Accounts.Money;

namespace Eventuous.Tests.Application;

public class SnapshotServiceTests {
    static readonly StreamName Stream = new("Account-42");

    readonly RecordingStore _raw = new();

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldStoreSnapshotWithEvents(ServiceType type, CancellationToken cancellationToken) {
        await Seed(cancellationToken, new DepositV2(10), new DepositV2(15));
        object[]? history = null;
        var       service = CreateService(type, new() { OnHistory = x => history = x });

        var result = await Handle(service, cancellationToken, new Deposited(new(5)));

        await Assert.That(result.State.Balance).IsEqualTo(new Money(30));
        await Assert.That(result.Changes.Select(x => x.Event).SequenceEqual([new Deposited(new(5))])).IsTrue();
        await Assert.That(_raw.Writes).IsEqualTo(1);
        await AssertStored(cancellationToken, new DepositV2(10), new DepositV2(15), new DepositV2(5), new Marked(new BalanceV1(30)));

        var reads = _raw.Reads;
        result = await Handle(service, cancellationToken, new Deposited(new(1)));

        await Assert.That(result.State.Balance).IsEqualTo(new Money(31));
        await Assert.That(history!.SequenceEqual([new BalanceBroughtForward(new(30))])).IsTrue();
        await Assert.That(_raw.Reads - reads).IsEqualTo(1);
    }

    // The table in the plan and the docs
    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldStoreStreamFromExample(ServiceType type, CancellationToken cancellationToken) {
        var service = CreateService(type);

        foreach (var evt in new object[] {
                     new PeriodOpened(100), new Deposited(new(10)), new Deposited(new(10)), new Deposited(new(10)), new Deposited(new(5)), new DayClosed(),
                 }) {
            await Handle(service, cancellationToken, evt);
        }

        await AssertStored(
            cancellationToken,
            new PeriodOpened(100),
            new DepositV2(10),
            new DepositV2(10),
            new DepositV2(10),
            new Marked(new BalanceV1(130)),
            new DepositV2(5),
            new DayClosed(),
            new Marked(new BalanceV1(135))
        );

        var store  = _raw.WithPersistence(CreateCatalog());
        var loaded = await store.LoadState<AccountState>(Stream, cancellationToken: cancellationToken);
        var full   = await store.LoadFullHistory<AccountState>(Stream, cancellationToken: cancellationToken);

        await Assert.That(loaded.Events.SequenceEqual([new BalanceBroughtForward(new(135))])).IsTrue();
        await Assert.That(loaded.StreamVersion).IsEqualTo(new ExpectedStreamVersion(7));
        await Assert.That(full.State.Balance).IsEqualTo(new Money(135));
        await Assert.That(full.StreamVersion).IsEqualTo(new ExpectedStreamVersion(7));
        await Assert.That(full.Events.Length).IsEqualTo(6);
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldStoreSnapshotForExistingLongStream(ServiceType type, CancellationToken cancellationToken) {
        await Seed(cancellationToken, [.. Enumerable.Repeat(new DepositV2(1), 1200)]);
        object[]? history = null;
        var       service = CreateService(type, new() { OnHistory = x => history = x });

        await Handle(service, cancellationToken, new Deposited(new(1)));
        await Assert.That(history!.Length).IsEqualTo(1200);

        await Handle(service, cancellationToken, new Deposited(new(1)));
        await Assert.That(history.SequenceEqual([new BalanceBroughtForward(new(1201))])).IsTrue();
    }

    public static IEnumerable<Func<(ServiceType, string, string, bool)>> Batches() {
        (string Seed, string Batch, bool Expected)[] cases = [
            // D is a deposit, P opens a period, C closes a day, S is a snapshot
            ("D", "D", false),
            ("DD", "D", true),
            ("DDDD", "D", true),
            ("D", "DDD", true),
            ("DDS", "DD", false),
            ("DDS", "DDD", true),
            ("DDP", "DD", false),
            ("PDD", "D", true),
            ("DD", "PD", false),
            ("DD", "DPD", false),
            ("DD", "DP", false),
            ("", "PDDD", true),
            ("", "C", true),
            ("DD", "CPD", false),
            ("DD", "PC", true),
        ];

        return from type in new[] { ServiceType.Aggregate, ServiceType.Functional }
            from x in cases
            select (Func<(ServiceType, string, string, bool)>)(() => (type, x.Seed, x.Batch, x.Expected));
    }

    [Test]
    [MethodDataSource(nameof(Batches))]
    public async Task ShouldCountEventsSinceReplayPoint(ServiceType type, string seed, string batch, bool expected, CancellationToken cancellationToken) {
        if (seed.Length > 0) {
            await Append(cancellationToken, [
                    .. seed.Select(x => x switch {
                            'D' => Event(new DepositV2(1)),
                            'P' => Event(new PeriodOpened(1)),
                            _   => MarkedEvent(new BalanceV1(1)),
                        }
                    ),
                ]
            );
        }

        object[] events = [.. batch.Select(object (x) => x switch { 'D' => new Deposited(new(1)), 'P' => new PeriodOpened(1), _ => new DayClosed() })];
        await Handle(CreateService(type), cancellationToken, events);

        var stored = await Read(cancellationToken);
        await Assert.That(stored.Length).IsEqualTo(seed.Length + batch.Length + (expected ? 1 : 0));
        await Assert.That(IsMarked(stored[^1])).IsEqualTo(expected);
    }

    [Test]
    [Arguments(ServiceType.Aggregate, ExpectedState.New)]
    [Arguments(ServiceType.Aggregate, ExpectedState.Any)]
    [Arguments(ServiceType.Functional, ExpectedState.New)]
    [Arguments(ServiceType.Functional, ExpectedState.Any)]
    public async Task ShouldStoreSnapshotOnNewStream(ServiceType type, ExpectedState expectedState, CancellationToken cancellationToken) {
        var deposit = new Deposited(new(1));

        await Handle(CreateService(type, new() { ExpectedState = expectedState }), cancellationToken, deposit, deposit, deposit);

        await AssertStored(cancellationToken, new DepositV2(1), new DepositV2(1), new DepositV2(1), new Marked(new BalanceV1(3)));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldNotStoreSnapshotWithAmendedVersion(ServiceType type, CancellationToken cancellationToken) {
        await Seed(cancellationToken, new DepositV2(1), new DepositV2(1));
        var service = CreateService(type, new() { AmendAppend = (append, _) => append with { ExpectedVersion = ExpectedStreamVersion.Any } });

        await Handle(service, cancellationToken, new Deposited(new(1)));

        await AssertStored(cancellationToken, new DepositV2(1), new DepositV2(1), new DepositV2(1));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldNotStoreSnapshotWithoutEvents(ServiceType type, CancellationToken cancellationToken) {
        await Seed(cancellationToken, [.. Enumerable.Repeat(new DepositV2(1), 5)]);

        await Handle(CreateService(type), cancellationToken);

        await Assert.That(_raw.Writes).IsEqualTo(0);
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldLeaveNoSnapshotOnConflict(ServiceType type, CancellationToken cancellationToken) {
        await Seed(cancellationToken, new DepositV2(1), new DepositV2(1));

        // Runs between the load and the append
        var service = CreateService(
            type,
            new() { OnHistory = _ => _raw.AppendEvents(Stream, ExpectedStreamVersion.Any, [Event(new DepositV2(7))], cancellationToken).GetAwaiter().GetResult() }
        );

        var result = await service.Handle(new Execute("42", [new Deposited(new(1))]), cancellationToken);

        await Assert.That(result.Success).IsFalse();
        await AssertStored(cancellationToken, new DepositV2(1), new DepositV2(1), new DepositV2(7));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldGiveIdToSnapshotFunction(ServiceType type, CancellationToken cancellationToken) {
        var store = CreateTouchedStore();

        await Handle(CreateService<TouchedState>(type, store, new()), cancellationToken, new Touched());
        // The first one is a new stream, the second one is loaded
        await Handle(CreateService<TouchedState>(type, store, new()), cancellationToken, new Touched());

        var snapshot = new Marked(new TouchedSnapshot(new("42")));
        await AssertStored(cancellationToken, new Touched(), snapshot, new Touched(), snapshot);
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldGiveIdToSnapshotFunctionForNewStream(ServiceType type, CancellationToken cancellationToken) {
        var service = CreateService<TouchedState>(type, CreateTouchedStore(), new() { ExpectedState = ExpectedState.New });

        await Handle(service, cancellationToken, new Touched());

        await AssertStored(cancellationToken, new Touched(), new Marked(new TouchedSnapshot(new("42"))));
    }

    [Test]
    public async Task ShouldNotStoreSnapshotWithoutId(CancellationToken cancellationToken) {
        // Other tests can write to the same event source
        var id     = "without-id";
        var stream = new StreamName($"Account-{id}");
        var errors = new ConcurrentQueue<string>();

        using var listener = new TestEventListener(
            evt => {
                if (evt.EventName == "UnableToCreateSnapshot" && evt.Payload!.Contains(stream.ToString())) errors.Enqueue(string.Join(" ", evt.Payload));
            },
            "eventuous.persistence"
        );

        var store   = CreateTouchedStore();
        var service = CreateService<TouchedState>(ServiceType.Functional, store, new() { UseStreamName = true });
        (await service.Handle(new Execute(id, [new Touched()]), cancellationToken)).ThrowIfError();

        var loaded = await store.LoadAggregate<Account<TouchedState>, TouchedState>(stream, cancellationToken: cancellationToken);
        loaded.Emit(new Touched());
        await store.StoreAggregate<Account<TouchedState>, TouchedState>(stream, loaded, cancellationToken: cancellationToken);

        var stored = await _raw.ReadStream(stream, StreamReadPosition.Start, cancellationToken: cancellationToken);
        await Assert.That(stored.Select(x => x.Payload!).SequenceEqual([new Touched(), new Touched()])).IsTrue();
        await Assert.That(errors.Count).IsEqualTo(2);
        await Assert.That(errors.All(x => x.Contains("has no ID"))).IsTrue();
    }

    [Test]
    [MatrixDataSource]
    public async Task ShouldStoreEventsWhenSnapshotFails(
            [Matrix(ServiceType.Aggregate, ServiceType.Functional)] ServiceType type,
            [Matrix("throws", "null", "derived", "converter")]      string      failure,
            CancellationToken                                                   cancellationToken
        ) {
        // Other tests can write to the same event source
        var id     = $"{type}{failure}";
        var stream = new StreamName($"Account-{id}");
        var errors = new ConcurrentQueue<string>();

        using var listener = new TestEventListener(
            evt => {
                if (evt.EventName == "UnableToCreateSnapshot" && evt.Payload!.Contains(stream.ToString())) errors.Enqueue(string.Join(" ", evt.Payload));
            },
            "eventuous.persistence"
        );

        var map = EventMap.Create(m => m
            .Map<Deposited, DepositV2>("deposited", e => new(e.Amount.Value), e => new(new(e.Amount)))
            .Map<PeriodOpened>("opened")
            .Map<BalanceBroughtForward, BalanceV1>(
                "balance",
                e => failure == "converter" ? throw new FormatException("Broken") : new(e.Balance.Value),
                e => new(new(e.Amount))
            )
        );

        var catalog = PersistenceCatalog.Create(
            c => c.Store().Stream<AccountId>(
                "Account",
                map,
                s => s.For<AccountState>(state => state.Snapshot<BalanceBroughtForward>(x => failure switch {
                                "throws"  => throw new FormatException("Broken"),
                                "null"    => null!,
                                "derived" => new DerivedBalance(x.Balance),
                                _         => new(x.Balance),
                            }
                        )
                        .Every(1)
                        .InSameStream()
                )
            ),
            new TypeMapper()
        );

        var result = await CreateService<AccountState>(type, _raw.WithPersistence(catalog), new())
            .Handle(new Execute(id, [new Deposited(new(1))]), cancellationToken);

        result.ThrowIfError();
        var stored = await _raw.ReadStream(stream, StreamReadPosition.Start, cancellationToken: cancellationToken);
        await Assert.That(stored.Select(x => x.Payload!).SequenceEqual([new DepositV2(1)])).IsTrue();
        await Assert.That(errors.Count).IsEqualTo(1);
        await Assert.That(errors.Single()).Contains(nameof(AccountState));
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldHideSnapshotFromAmendments(ServiceType type, CancellationToken cancellationToken) {
        await Seed(cancellationToken, new DepositV2(1), new DepositV2(1));
        var seen = new List<object?>();

        var service = CreateService(
            type,
            new() {
                AmendAppend = (append, _) => {
                    seen.AddRange(append.Events.Select(x => x.Data));

                    return append;
                },
                AmendEvent = (evt, _) => {
                    seen.Add(evt.Payload);

                    return evt;
                },
            }
        );

        await Handle(service, cancellationToken, new Deposited(new(1)));

        await Assert.That(seen.SequenceEqual([new Deposited(new(1)), new Deposited(new(1))])).IsTrue();
        await Assert.That(IsMarked((await Read(cancellationToken))[^1])).IsTrue();
    }

    // Protection of the mark and the snapshot types

    [Test]
    [Arguments(ServiceType.Aggregate, true)]
    [Arguments(ServiceType.Aggregate, false)]
    [Arguments(ServiceType.Functional, true)]
    [Arguments(ServiceType.Functional, false)]
    public async Task ShouldRemoveCopiedMark(ServiceType type, bool declared, CancellationToken cancellationToken) {
        var copied = MarkedEvent(new BalanceV1(1));
        copied.Metadata["tenant"] = "one";
        // All the events get the same instance
        var options = new Options { UseStreamName = !declared, AmendEvent = (evt, _) => evt with { Id = copied.Id, Metadata = copied.Metadata } };
        var service = declared ? CreateService(type, options) : CreateService<AccountState>(type, _raw, options);

        await Handle(service, cancellationToken, new Deposited(new(1)), new Deposited(new(2)));

        var stored = _raw.Appended;

        await Assert.That(stored.Count).IsEqualTo(2);
        await Assert.That(stored.Any(x => x.Metadata.ContainsKey(MetaTags.Snapshot))).IsFalse();
        await Assert.That(stored.All(x => x.Metadata.GetString("tenant") == "one")).IsTrue();
        await Assert.That(copied.Metadata.ContainsKey(MetaTags.Snapshot)).IsTrue();
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectSnapshotTypeFromHandler(ServiceType type, CancellationToken cancellationToken) {
        var command = new Execute("42", [new Deposited(new(1)), new BalanceBroughtForward(new(1))]);
        var store   = _raw.WithPersistence(CreateCatalog());

        await AssertRejected(CreateService<AccountState>(type, store, new()));
        // Another state in the same store
        await AssertRejected(CreateService<FraudDetectionState>(type, store, new()));

        return;

        async Task AssertRejected<TState>(ICommandService<TState> service) where TState : State<TState>, new() {
            var exception = await Assert.That(() => service.Handle(command, cancellationToken)!).ThrowsExactly<InvalidOperationException>();

            await Assert.That(exception!.Message).Contains(nameof(BalanceBroughtForward));
            await Assert.That(_raw.Writes).IsEqualTo(0);
        }
    }

    // Test fixture

    [Test]
    public async Task ShouldLeaveSnapshotsOutOfFixture() {
        var store   = _raw.WithPersistence(CreateCatalog());
        var service = CreateService<AccountState>(ServiceType.Functional, store, new());

        await CommandServiceFixture.ForService(() => service, _raw)
            .Given(Stream, new DepositV2(1), new DepositV2(1))
            .When(new Execute("42", [new Deposited(new(1))]))
            .Then(result => {
                    result.ResultIsOk();
                    result.FullStreamEventsAre(new DepositV2(1), new DepositV2(1), new DepositV2(1));
                    result.NewStreamEventsAre(new DepositV2(1));
                    result.StreamIs(x => x.Length.ShouldBe(4));
                }
            );
    }

    [Test]
    [Arguments(ServiceType.Aggregate)]
    [Arguments(ServiceType.Functional)]
    public async Task ShouldRejectDuplicatePaymentAfterSnapshot(ServiceType type, CancellationToken cancellationToken) {
        var typeMapper = new TypeMapper();
        typeMapper.RegisterKnownEventTypes(typeof(BookingEvents.RoomBooked).Assembly);

        var store = _raw.WithPersistence(
            PersistenceCatalog.Create(
                c => c.Store().Stream<BookingId>(
                    "Booking",
                    EventMap.Create(_ => { }),
                    s => s.For<BookingState>(state => state.Snapshot<BookingEvents.BookingSnapshot>(x => x.ToSnapshot()).Every(1).InSameStream())
                ),
                typeMapper
            )
        );

        ICommandService<BookingState> service = type == ServiceType.Aggregate ? new BookingService(store, typeMapper: typeMapper) : new BookingByIdService(store);

        var payment = new Commands.RecordPayment(new("1"), "payment", new(10), DateTimeOffset.UnixEpoch);

        (await service.Handle(new Commands.BookRoom("1", "room", new(2026, 1, 1), new(2026, 1, 2), 100), cancellationToken)).ThrowIfError();
        (await service.Handle(payment, cancellationToken)).ThrowIfError();
        await Assert.That(_raw.Appended.Count(x => x.Payload is BookingEvents.BookingSnapshot)).IsEqualTo(2);
        var writes = _raw.Writes;

        var repeated = await service.Handle(payment, cancellationToken);

        repeated.ThrowIfError();
        await Assert.That(repeated.Get()!.Changes).IsEmpty();
        await Assert.That(repeated.Get()!.State.AmountPaid).IsEqualTo(new Sut.Domain.Money(10));
        await Assert.That(_raw.Writes).IsEqualTo(writes);
    }

    // Helpers

    static PersistenceCatalog CreateCatalog()
        => PersistenceCatalog.Create(
            c => c.Store()
                .Stream<AccountId>(
                    "Account",
                    AccountEventMap.Create(),
                    s => s.For<AccountState>(state => state
                            .ReplayFrom<PeriodOpened>()
                            .Snapshot<BalanceBroughtForward>(x => new(x.Balance))
                            .Every(3)
                            .OrAfter<DayClosed>()
                            .InSameStream()
                        )
                        .For<FraudDetectionState>()
                ),
            new TypeMapper()
        );

    IEventStore CreateTouchedStore()
        => _raw.WithPersistence(
            PersistenceCatalog.Create(
                c => c.Store().Stream<AccountId>(
                    "Account",
                    EventMap.Create(m => m.Map<Touched>("touched").Map<TouchedSnapshot>("touched-snapshot")),
                    s => s.For<TouchedState>(state => state.Snapshot<TouchedSnapshot>(x => new(x.Id)).Every(1).InSameStream())
                ),
                new TypeMapper()
            )
        );

    ICommandService<AccountState> CreateService(ServiceType type, Options? options = null)
        => CreateService<AccountState>(type, _raw.WithPersistence(CreateCatalog()), options ?? new());

    static ICommandService<TState> CreateService<TState>(ServiceType type, IEventStore store, Options options) where TState : State<TState>, new()
        => type == ServiceType.Aggregate ? new AggregateService<TState>(store, options) : new FunctionalService<TState>(store, options);

    static async Task<Result<TState>.Ok> Handle<TState>(ICommandService<TState> service, CancellationToken cancellationToken, params object[] events)
        where TState : State<TState>, new() {
        var result = await service.Handle(new Execute("42", events), cancellationToken);
        result.ThrowIfError();

        return result.Get()!;
    }

    static NewStreamEvent Event(object payload) => new(Guid.NewGuid(), payload, new());

    static NewStreamEvent MarkedEvent(object payload) {
        var id = Guid.NewGuid();

        return new(id, payload, new() { [MetaTags.Snapshot] = id.ToString("D") });
    }

    static bool IsMarked(StreamEvent evt) => evt.Metadata.GetString(MetaTags.Snapshot) == evt.Id.ToString("D");

    // Doesn't use the interfaces, so the calls aren't counted
    Task Append(CancellationToken cancellationToken, NewStreamEvent[] events)
        => _raw.AppendEvents(Stream, ExpectedStreamVersion.NoStream, events, cancellationToken);

    Task Seed(CancellationToken cancellationToken, params object[] payloads) => Append(cancellationToken, [.. payloads.Select(Event)]);

    async Task<StreamEvent[]> Read(CancellationToken cancellationToken) {
        var events = new List<StreamEvent>();
        await foreach (var evt in _raw.ReadEvents(Stream, StreamReadPosition.Start, int.MaxValue, cancellationToken)) events.Add(evt);

        return [.. events];
    }

    async Task AssertStored(CancellationToken cancellationToken, params object[] expected) {
        var events = await Read(cancellationToken);

        await Assert.That(events.Select(x => IsMarked(x) ? new Marked(x.Payload!) : x.Payload!).SequenceEqual(expected)).IsTrue();
    }

    record Marked(object Payload);

    // A state with an identity only gets snapshots when it's used by ID
    class BookingByIdService : CommandService<BookingState> {
        public BookingByIdService(IEventStore store) : base(store) {
            On<Commands.BookRoom>()
                .InState(ExpectedState.New)
                .GetId(cmd => new BookingId(cmd.BookingId))
                .Act(cmd => [new BookingEvents.RoomBooked(cmd.RoomId, cmd.CheckIn, cmd.CheckOut, cmd.Price)]);

            On<Commands.RecordPayment>()
                .InState(ExpectedState.Existing)
                .GetId(cmd => cmd.BookingId)
                .Act((state, _, cmd) => state.HasPayment(cmd.PaymentId) ? [] : [new BookingEvents.BookingPaymentRegistered(cmd.PaymentId, cmd.Amount.Amount)]);
        }
    }

    record DerivedBalance(Money Balance) : BalanceBroughtForward(Balance);

    record Touched;

    record TouchedSnapshot(AccountId AccountId);

    record TouchedState : State<TouchedState, AccountId> {
        public TouchedState() => On<TouchedSnapshot>((s, _) => s);
    }

    record Execute(string AccountId, object[] Events);

    record Options {
        public ExpectedState         ExpectedState { get; init; } = ExpectedState.Any;
        public bool                  UseStreamName { get; init; }
        public Action<object[]>?     OnHistory     { get; init; }
        public AmendAppend<Execute>? AmendAppend   { get; init; }
        public AmendEvent<Execute>?  AmendEvent    { get; init; }
    }

    class Account<TState> : Aggregate<TState> where TState : State<TState>, new() {
        public void Emit(object evt) => Apply(evt);
    }

    class AggregateService<TState> : CommandService<Account<TState>, TState, AccountId> where TState : State<TState>, new() {
        public AggregateService(IEventStore store, Options options) : base(store) {
            var builder = On<Execute>().InState(options.ExpectedState).GetId(cmd => new(cmd.AccountId));
            if (options.AmendEvent != null) builder.AmendEvent(options.AmendEvent);

            var handler = builder.Act((account, cmd) => {
                    options.OnHistory?.Invoke(account.Original);
                    foreach (var evt in cmd.Events) account.Emit(evt);
                }
            );
            if (options.AmendAppend != null) handler.AmendAppend(options.AmendAppend);
        }
    }

    class FunctionalService<TState> : CommandService<TState> where TState : State<TState>, new() {
        public FunctionalService(IEventStore store, Options options) : base(store) {
            var state = On<Execute>().InState(options.ExpectedState);

            var builder = options.UseStreamName
                ? state.GetStream(cmd => new($"Account-{cmd.AccountId}"))
                : state.GetId(cmd => new AccountId(cmd.AccountId));
            if (options.AmendEvent != null) builder.AmendEvent(options.AmendEvent);

            var handler = builder.Act((_, history, cmd) => {
                    options.OnHistory?.Invoke(history);

                    return cmd.Events;
                }
            );
            if (options.AmendAppend != null) handler.AmendAppend(options.AmendAppend);
        }
    }
}
