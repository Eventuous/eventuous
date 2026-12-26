# Declarative persistence, upcasting and snapshots

Proposal for [#168](https://github.com/Eventuous/eventuous/issues/168),
[#82](https://github.com/Eventuous/eventuous/issues/82) and
[#468](https://github.com/Eventuous/eventuous/issues/468#issuecomment-3606699784).
The C# below sketches a proposed interface.

## Proposal

Let an application change a domain event from a decimal amount to a `Money` value object
while keeping every existing stream readable. Give projections the option to consume the
same domain event across all stored versions. Keep `Apply` and `State.When` in domain terms.

Three declarations answer different questions.

* An **event map** declares the stored names and shapes, the current writer and the readers
  for historical versions. A command handler and a subscription can share it.
* A **stream description** declares how an identity maps to a physical stream, where
  replay can start for a given state and when and where to save snapshots.
* A **retention policy** declares when committed business events allow the host to
  archive or remove history.

`AddPersistence` binds an event map and an optional stream description to a state.
Together they form its persistence profile. Retention is a separate opt-in. Existing
applications keep their type registrations, stream names, full replay and append behavior.

## An event map for a single-currency account

Suppose only the balance matters for account decisions. The domain uses `Money`.
Only persisted types need wire names.

```csharp
// Domain
public readonly record struct Money(decimal Value) {
    public static Money operator +(Money a, Money b) => new(a.Value + b.Value);
}

public record AccountId(string Value) : Id(Value);
public record Deposited(Money Amount);
public record DayClosed;
public record PeriodOpened(decimal OpeningAmount);
public record BalanceBroughtForward(Money Balance);

public record AccountState : State<AccountState> {
    public Money Balance { get; init; } = new(0);

    public AccountState() {
        On<Deposited>((s, e) => s with { Balance = s.Balance + e.Amount });
        On<PeriodOpened>((_, e) => new AccountState { Balance = new(e.OpeningAmount) });
        On<BalanceBroughtForward>((_, e) => new AccountState { Balance = e.Balance });
    }
}

// Persistence contracts
public record DepositV1(long Cents);
public record DepositV2(decimal Amount);
public record BalanceV1(decimal Amount);
```

```csharp
var accountEvents = EventMap.Create(m => {
    m.Map<DayClosed>("account.day-closed.v1");
    m.Map<PeriodOpened>("account.period-opened.v1");

    m.Map<Deposited, DepositV2>(
        "account.deposited.v2",
        toStored: e => new(e.Amount.Value),
        toDomain: e => new(new Money(e.Amount))
    );
    m.Read<DepositV1, Deposited>(
        "account.deposited.v1",
        e => new(new Money(e.Cents / 100m))
    );

    m.Map<BalanceBroughtForward, BalanceV1>(
        "account.balance.v1",
        toStored: e => new(e.Balance.Value),
        toDomain: e => new(new Money(e.Amount))
    );
});

services.AddEventStore<MyStore>();
services.AddPersistence<AccountState>(accountEvents);
```

Start with `Map<T>("name")` when the domain event already has the desired shape. If the
domain later adopts a value object, switch to `Map<D, T>("name", ...)` and keep the stored
type, name and JSON unchanged. An event without a rule passes through unchanged and
still needs its usual type registration.

### Upcasting

When the stored shape also evolves, keep **one writer and as many readers as needed**.
`Map<D, P>` supplies both directions for the current version. Each `Read<P, D>` converts
an older stored contract directly to the same domain event.

| Operation | Stored contract | Domain event |
| --- | --- | --- |
| Read `account.deposited.v1` | `DepositV1(1250)` | `Deposited(Money(12.50))` |
| Read `account.deposited.v2` | `DepositV2(12.50)` | `Deposited(Money(12.50))` |
| Write a new deposit | `DepositV2(12.50)` | `Deposited(Money(12.50))` |

Deploy readers before switching writers. The same approach works for historical
snapshot contracts. Match exact CLR types. Each conversion takes a single event and
returns a single event deterministically. A failed conversion is an error.
Splitting an event, combining events or looking up missing facts is outside this map's scope.

### Sharing a map with a projection

Raw reads and subscriptions receive stored contracts by default. A projection may opt
into the read side of a map on its subscription builder.

```csharp
subscription.UseEventMap(accountEvents);
```

Both versions now reach `On<Deposited>`. Another subscription can still handle
`DepositV1` and `DepositV2` separately. The mapped subscription keeps its own stream
selection and consumes the same history. It inherits no snapshot or retention settings.

Apply the map once after deserialization and before
[`DefaultConsumer`](../../src/Core/src/Eventuous.Subscriptions/Consumers/DefaultConsumer.cs)
creates a typed context. Replace the message for dispatch and preserve the original
`MessageType`, ID, metadata, positions, cancellation and handling results. A conversion
error follows the subscription's failure policy. A gateway forwarding the original
contract can stay on the default path.

### How names reach the serializer

The name always belongs to the stored type. The serializer resolves
`account.deposited.v2` to `DepositV2` before the event map runs.
Keep overloads of `Map<D, P>` and `Read<P, D>`
without a name for contracts already registered via `[EventType]` or `AddType`.

Collect declarations at startup. Apply explicit names using
[`TypeMapper.AddType<P>(name)`](../../src/Core/src/Eventuous.Shared/TypeMap/TypeMapper.cs)
on the mapper used by the serializer before any reads or writes, including subscriptions.
For a custom read-only [`ITypeMapper`](../../src/Core/src/Eventuous.Shared/TypeMap/ITypeMapper.cs),
verify that both lookups already agree. A separate consumer process needs the same wire
registrations and can use `AddType` without importing the domain or its conversion rules.

* Enforce one name per stored type and one stored type per name **per mapper**, across all
  event maps sharing it. Repeating the same pair is harmless. Reject blank names,
  conflicts with existing registrations and ambiguous conversions at startup.
* Check the reverse lookup before adding a name. Today's `AddType` can overwrite the
  reverse entry when a different type claims the same name. Enforce uniqueness in the
  registration path itself so registration order cannot change what a reader gets.
* Reject competing writers for a domain event and competing readers for a stored type
  within one map. Never infer a persistent name from a CLR class name.

### Analyzer and generator support

[EVTC001](../../src/Core/gen/Eventuous.Shared.Generators/EventUsageAnalyzer.cs) currently
searches the usage's syntax tree for explicit `AddType` calls. Collect registrations and
usages by method symbol across the compilation once, then report unresolved usages at
compilation end. Separate two checks.

* **Domain usage.** A matching `Map<D, P>` in the selected map covers `Apply<D>` and
  `State.On<D>`. A historical `Read<P, D>` covers replay only. It cannot satisfy a
  missing writer for `D`. For functional handlers, check the returned events.
* **Stored contracts.** A named `Map<T>`, `Map<D, P>` or `Read<P, D>` registers the stored
  type for wire usage, including subscription handlers. Mapping `D` to `P` gives no wire
  name to `D`. Diagnose conflicting constant names where the mapper scope is known.

A domain assembly cannot see a host that references it. Let projects that declare
persistence elsewhere opt into deferring domain checks to host startup. Validate known
`On<T>` types against the active profile there and check actual writes before append.

For subscriptions, check raw handlers against wire registrations and mapped handlers
against the map's outputs and pass-through types. Move the registration warning in
[`EventHandler.On<T>`](../../src/Core/src/Eventuous.Subscriptions/Handlers/EventHandler.cs)
to where the selected subscription map is known. Validate conditional registrations
and computed names at startup.

Keep [attribute discovery](../../src/Core/gen/Eventuous.Shared.Generators/TypeMappingsGenerator.cs)
for existing users. Fluent calls register names when the host executes them. Generating
global registrations from every call site would activate profiles the host never selected.
For static JSON serialization, include each stored type in the application's
[`JsonSerializerContext`](../../src/Core/src/Eventuous.Serialization/DefaultStaticEventSerializer.cs).

## State-specific persistence

### Stream descriptions

An account's stream name is part of its persistence contract. Renaming the aggregate
to `BankAccount` should leave account 42 at `Account-42`. To declare the prefix and
keep full replay, replace the `AddPersistence` call above with this one.

```csharp
services.AddPersistence<AccountState, AccountId>(accountEvents, stream => {
    stream.Name("Account");
});
```

`Name("Account")` is shorthand for `Name(id => new($"Account-{id.Value}"))`. The
function form returns a `StreamName` and can reproduce an existing naming convention.
Changing the rule redirects future reads and writes. It leaves existing streams in
place, so check that IDs still resolve to their original names before switching.

The same declaration can also describe how to restore the balance and when to save it.

```csharp
services.AddPersistence<AccountState, AccountId>(accountEvents, stream => {
    stream.Name(id => new($"Account-{id.Value}"));
    stream.ReplayFrom<PeriodOpened>();

    stream.Snapshot<BalanceBroughtForward>(s => new(s.Balance))
        .Every(100)
        .OrAfter<DayClosed>()
        .InSeparateStream(source => new($"BalanceSnapshots-{source}"));
});
```

`ReplayFrom<E>` declares an existing business event sufficient to initialize the state
from empty. It stays visible to projections and needs no extra write. `Snapshot<E>`
generates an event from the final state when due. Its type is reserved for that purpose.
Both go through the ordinary event map and `State.When`.

The placement function receives the resolved source name. For `Account-42` it yields
`BalanceSnapshots-Account-42`. Use `.InSameStream()` instead to append the snapshot
with the business events. Either way, replay points and snapshots belong to a particular
state reading that stream. A `FraudDetectionState` reading `Account-42` can use the same
event map and still replay every deposit, including those before `PeriodOpened`.

### Resolving a stream

Today three conventions happen to agree for `Account`, `AccountState` and `AccountId`.
Renaming the aggregate alone makes the difference visible.

| Caller | Default prefix | After renaming the aggregate to `BankAccount` |
| --- | --- | --- |
| [Aggregate command](../../src/Core/src/Eventuous.Persistence/StreamNameFactory.cs) | Aggregate type | `BankAccount-42` |
| [Functional `GetStream(string)` helper](../../src/Core/src/Eventuous.Application/FunctionalService/CommandService.cs) | [State type without `State`](../../src/Core/src/Eventuous.Shared/Store/StreamName.cs) | `Account-42` |
| `LoadState` with an empty [`StreamNameMap`](../../src/Core/src/Eventuous.Persistence/StreamNameMap.cs) | ID type without `Id` | `Account-42` |

Aggregate commands already supply an ID. Add `GetId` and `GetIdAsync` alongside
[`GetStream` and `GetStreamAsync`](../../src/Core/src/Eventuous.Application/FunctionalService/CommandHandlerBuilder.cs)
so a functional command can supply the same ID.

```csharp
// In a CommandService<AccountState> handling Deposit(string AccountId, Money Amount)
On<Deposit>()
    .InState(ExpectedState.Existing)
    .GetId(cmd => new AccountId(cmd.AccountId))
    .Act((_, _, cmd) => [new Deposited(cmd.Amount)]);
```

* **Given an ID**, apply the declared name for the selected store and state. Both
  command styles and the ID overloads of `LoadAggregate`, `LoadState` and `StoreAggregate`
  use the same rule. The new functional `GetId` path and a new
  `store.LoadState<AccountState, AccountId>(id)` overload require a matching description.
  Reject a mismatched ID type before accessing the store.
* **Given a physical name**, use it verbatim. This covers `GetStream`, `GetStreamAsync`
  and direct overloads taking a `StreamName`. The state's event map, replay rules and
  snapshot placement still apply. For example, an explicit `Legacy-42` uses
  `BalanceSnapshots-Legacy-42`.
* **Without a declared name**, keep existing `StreamNameMap` registrations and defaults.
  Use `AddPersistence<TState>` to configure mapping, replay and snapshots while keeping
  those conventions. `AddPersistence<TState, TId>` requires a `Name` rule. It takes
  precedence over the legacy map for that store and state only.

### Events that stay local

Reserve a future profile rule `Ignore<T>()` for notifications that no decision depends on.
Exclude them from the append, snapshot triggers and committed changes. An all-ignored batch
performs no write and leaves the loaded revision alone. A null converter result is an error.

There is a limit to what a mapper can enforce. [Aggregate.Apply](../../src/Core/src/Eventuous.Domain/Aggregate.cs)
has already folded the event and added it to `Current`. Even a handler-free event can affect
`EnsureExists` or a history scan. Reject known state handlers and replay points as ignorable.
Require an explicit model equivalence check for a custom fold, or disallow omission there.
If the event changes future decisions, persist it or model the local output outside `Apply`.
Leave omission out of the first mapping release until these checks are in place.

## Where the code lives

Put the immutable `EventMap` in `Eventuous.Serialization`, which both
[`Eventuous.Persistence`](../../src/Core/src/Eventuous.Persistence/Eventuous.Persistence.csproj)
and [`Eventuous.Subscriptions`](../../src/Core/src/Eventuous.Subscriptions/Eventuous.Subscriptions.csproj)
already reference. Creating a map has no global side effects. Register its stored types
when binding it to a serializer. Only the host selects which maps are active.

Keep stream resolution, typed load and commit in `Eventuous.Persistence`. Freeze one profile
per configured store and state. Reject competing descriptions or blank prefixes at startup.
Bind the profile to the resolved reader and writer outside tracing or tiering. A non-DI
caller or custom resolver can use `store.WithPersistence(profile)`. Raw `ReadEvents` and
`AppendEvents` keep working with physical names and stored contracts.

Resolve the source name once per command after selecting the store, including for a new
stream. Carry it through load, append and snapshot operations. Check that the writer
agrees with the reader's profile before appending. A custom naming function must be
deterministic. Reject an empty result or a separate snapshot name equal to the source
before any write.

| Possible seam | What the caller gets | Cost |
| --- | --- | --- |
| Raw reader/writer decorator | Transparent wiring | A raw append lacks the state type, final state and replay context. Filtering a raw read also changes paging semantics. |
| Strategy in each command service, as in [#479](https://github.com/Eventuous/eventuous/pull/479/files) | Fine-grained control | Both command styles have to coordinate storage and failure handling. Direct stores can bypass the strategy. |
| **Typed load and commit** | One declaration for both command styles and direct typed operations | The typed entry points must all use the same implementation. |

Keep two internal operations behind the existing typed extensions.

**Load** returns the physical stream head and the ordered domain inputs for the fold.
Resolve the persisted type via the normal serializer, then decode it through the event map
before testing for a replay point. A historical contract can therefore restore the same
domain event as today's contract. Replay points belong to one state type. Another state
reading the same stream may need its entire history.

[LoadAggregate](../../src/Core/src/Eventuous.Persistence/AggregateStore/AggregatePersistenceExtensions.cs)
passes the revision and domain inputs to `Aggregate.Load`.
[LoadState](../../src/Core/src/Eventuous.Persistence/StateStore/StateStoreFunctions.cs)
passes them to `FoldedEventStream`. Each folds once and retains existing ID initialization.
`Original` and functional history both contain what was used to restore state, including a replay
event when present. This preserves the [earlier decision on history](https://github.com/Eventuous/eventuous/pull/219#issuecomment-1567039481).
Provide a full-history load that decodes business events and skips generated snapshots.

**Commit** takes the resolved writer, stream, expected revision, ordered domain envelopes,
replay context and final state. `StoreAggregate` and both command services share it.
Keep `ProposedAppend` in Application. Run `AmendAppend` there, then apply handler and service
`AmendEvent` in today's order. Pass the resulting `NewStreamEvent` values into Persistence.
Map only the payload, preserving IDs, order and metadata. With a profile, reject amendments
that change the chosen stream or the sequence of domain facts behind the final state.
Allow metadata edits. Capture a snapshot only when the append checks precisely the revision used
to make the decision (including `NoStream` for creation). With `ExpectedStreamVersion.Any`,
another writer could have changed the state being captured.

Keep `Result.Changes` in domain terms for persisted business events. Materialize it before
writing. For a domain event without a registered name, use its CLR name for display.
[Change.FromEvent](../../src/Core/src/Eventuous.Application/Result.cs) currently calls a
[throwing lookup](../../src/Core/src/Eventuous.Shared/TypeMap/TypeMapperExtensions.cs), and the
command services defer enumeration until after append. A new mapping must work without
registering the domain type. Use the append's global position for the result.

## Snapshot semantics

The reference behavior is full replay of the business events. Accelerated replay must produce
**the same decision state, physical stream revision and outcome of the next command**.

For example, [Booking.HasPaymentRecord](../../test/Eventuous.Sut.Domain/Booking.cs) looks for
an event in `Current`. A payment before the snapshot disappears from that search. The
[functional handler](../../src/Core/test/Eventuous.Tests.Application/BookingFuncService.cs)
checks `BookingState.HasPayment` instead. A snapshot of the total alone breaks deduplication.
Keep full history for that aggregate until it consults state and the snapshot restores the
payment IDs too. Make shortened history an explicit opt-in per model.

Count persisted business events since the last usable replay point. Trigger when the count
reaches or crosses N, or on a matching business event in the new batch. Capture once at
batch end. A business replay point resets the count at its own position. Reject a
command that emits a reserved snapshot type. A normal `PeriodOpened` can occur anywhere
in the batch.

Suppose the stream is at revision 40 and a command deposits 10 then 5 into a zero balance.
If a snapshot is due, its location determines the revision to use on the next append.

| Placement | Commit | Next load with no further events |
| --- | --- | --- |
| Business events only | Deposits at 41 and 42 | Replay to balance 15, expect 42 |
| Same stream | One conditional append of both deposits and a snapshot of 15 at 43 | Apply the snapshot, expect 43 |
| Separate stream or store | Append both deposits, then save 15 covering revision 42 | Apply the snapshot, read from 43, expect 42 |

Use the reader's actual revision and the writer's `NextExpectedVersion`. `CurrentVersion`,
history length, the snapshot stream's position and `AppendEventsResult.NoOp` cannot supply
that value. A later snapshot refresh without new events uses the loaded revision.

* **Same stream.** Scan backwards to the newest compatible replay point, include it, then
  fold forward. Move to the oldest returned revision minus one, stopping at zero or an empty
  page. Mark generated snapshots in metadata and reserve a distinct snapshot contract
  for each model sharing the stream. Other models skip them during the fold but still
  observe the physical head. Consumers can skip technical records and still advance
  checkpoints. All-stream consumers can also see separate snapshot streams. Retain decoders
  for old in-stream snapshots wherever the provider deserializes before exposing metadata.
* **Separate stream or mutable store.** Share `ReadLatest` and `WriteIfNewer` semantics.
  Key by store/tenant, stream identity and model, including a generation if names can be
  reused. Give each model its own snapshot stream when several models snapshot the same
  source. Read contract, payload and covered revision atomically. Verify the snapshot
  belongs to the source and model and does not outrun the source head. Replay forward
  from the covered revision plus one. An empty tail preserves the covered revision.
  Ignore writes at the same or an older revision. For a separate stream, compare covered
  revisions and append conditionally against the observed snapshot stream revision.
  Re-read on conflict. Do not assume
  [multi-stream append](../../src/Core/src/Eventuous.Persistence/EventStore/IEventWriter.cs) is atomic.
* **Failure.** A rejected business append produces no snapshot. After a successful append,
  a failed external snapshot write is observable and independently retryable. The command
  remains successful. Fall back to full replay for a missing, stale-generation, unreadable
  or incompatible snapshot when history is available. Fail closed on gaps or undecodable
  business events. A missing source stream retains the caller's normal `failIfNotFound`
  behavior. Never manufacture state from an orphaned snapshot.

## Retention is a separate decision

For [#82](https://github.com/Eventuous/eventuous/issues/82#issuecomment-1094688145), let
`BookingArchived` freeze the booking through ordinary domain rules. The host can separately
declare what happens to storage in response to committed business events.

```csharp
retention.For<BookingState>().ArchiveAfter<BookingArchived>();
retention.For<AccountState>().KeepFrom<PeriodOpened>();
```

A durable subscriber resolves the stored contracts through the same mappings. It can
copy the stream and verify coverage. For period close, a policy can retain
`PeriodOpened` at its actual committed revision and remove only the prefix before it.
Require explicit retention opt-in, safe provider concurrency semantics and a recovery
strategy for every affected model and projection. Make the work idempotent and recheck
on conflict. [TieredEventReader](../../src/Core/src/Eventuous.Persistence/EventStore/TieredEventReader.cs)
can fill archived gaps on command reads. Rebuilding subscriptions needs its own history source.
A disposable snapshot never authorizes truncation.

## Scope and verification

The first implementation can deliver explicit event and stream names and upcasting with full replay
through both command styles and the direct extensions. Subscription mapping can ship
independently. Start snapshot support with `ReplayFrom` and the same-stream reader,
then add generated snapshots and separate storage. Each step leaves retention opt-in.

Test the attribute-free example through both serializers. Assert the exact outgoing event
name, deserialize old and current payloads, and verify the same state on replay. Cover a
name-only mapping, repeated identical registrations, collisions in both directions and
coexistence with attributes. Analyzer tests should split usage and registration across
files, exercise separate host and domain assemblies, and catch a read-only mapping used
for writes. Feed the same stream to mapped and raw subscriptions. Assert payload types,
original message identity, failure handling and checkpoint progression.

Write through an aggregate named `BankAccount`, handle a functional command by
`AccountId` and reload through both direct extensions. Assert that all use `Account-42`
under both forms of `Name`. Cover legacy defaults and custom maps, explicit stream names,
conflicting descriptions, ID mismatches and a snapshot name that aliases its source.
Read the same stream as two states. Verify that only the balance model shortens replay,
that both see the physical head and that separate snapshots follow the actual source name.

Reuse the banking example and [reviewer's reproduction cases](https://github.com/nmummau/eventuous/blob/2480e616eb11819b80b16656e08cbe4a30fc93fc/src/Testing/test/Eventuous.Tests.Snapshots/RESULTS.md)
from [PR #479](https://github.com/Eventuous/eventuous/pull/479). They describe commit
`a06a726`. Run contract tests against current providers. In particular, exercise mixed old
and new contracts, identity mapping, duplicate payment after restore, empty tails,
[exact page boundaries](https://github.com/Eventuous/eventuous/pull/479#discussion_r4226092418),
[mid-batch capture](https://github.com/Eventuous/eventuous/pull/479#discussion_r4226196049),
[failure after commit](https://github.com/Eventuous/eventuous/pull/479#discussion_r4226125921),
[torn reads](https://github.com/Eventuous/eventuous/pull/479#discussion_r4224872415) and
[delayed older writers](https://github.com/Eventuous/eventuous/pull/479#discussion_r4226294492).
