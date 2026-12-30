# Replay points and snapshots in the same stream

Third part of the [declarative persistence design](../../plans/2026-12-26-declarative-persistence-design.md), after the
stores and command services (#646) and event maps in subscriptions (#671). It covers #168 and #468, and replaces #479.

## Why

Loading a state replays its whole stream, so long streams make every command slower. Snapshots are the last part of the
persistence rework that blocks 1.0.

## Goals

* A state can start from an existing business event (`ReplayFrom`) or from a generated snapshot (`Snapshot`).
* A load that starts from a replay point gives **the same state and the same stream version** as a full replay, so the
  next command has the same outcome.
* One declaration works for both kinds of command services, `LoadState`, `LoadAggregate` and `StoreAggregate`.
* **It's optional.** A state without rules loads and stores as it does today.

## Not included

* Retention and `Ignore<T>()`. They come after 1.0.
* A snapshot store, see [Later: a snapshot store](#later-a-snapshot-store).
* Version numbers for snapshots or events. The stored contract is the version, see
  [Changing a snapshot](#changing-a-snapshot).
* Snapshots for states that aren't declared in `AddPersistence` or `PersistenceCatalog.Create`.

## Usage

```csharp
services.AddPersistence(p => p.Store()
    .Stream<AccountId>("Account", AccountEvents.Map, stream => {
        stream.For<AccountState>(state => {
            state.ReplayFrom<PeriodOpened>();

            state.Snapshot<BalanceBroughtForward>(s => new(s.Balance))
                .Every(100)
                .OrAfter<DayClosed>()
                .InSameStream();
        });
        stream.For<FraudDetectionState>();
    })
);
```

`.State<TState>(map, state => ...)` takes the same rules, for states that keep their existing stream names.

| Rule | Meaning |
| --- | --- |
| `ReplayFrom<E>()` | A business event that is enough to build the state from empty. A state can have several. |
| `Snapshot<E>(s => ...)` | Creates a snapshot event from the final state. A state can have one. |
| `.Every(n)` | Required, at least 1. Snapshot when `n` business events have been stored since the last replay point. |
| `.OrAfter<E>()` | Optional and repeatable. Also snapshot after this business event. |
| `.InSameStream()` | Required, so that adding other placements later doesn't need a default. |

The state handles both kinds of events with `On<E>`, like any other event.

## Approaches

How to deal with snapshots after the state changes:

* **A. A new stored contract (chosen).** Works like events do today, and needs nothing new.
* **B. A version number on the snapshot.** Shorter when only the meaning changes, but events would need the same. It can
  be added later without breaking anything.

Where the rules are applied:

* **A. In the typed load and commit (chosen).** All typed functions and both command services already use them, and they
  have the state type, the final state and the version.
* **B. A strategy in each command service, as in #479.** The logic is needed twice, and direct loads bypass it.
* **C. A decorator around the event store.** It doesn't know the state, and filtering events breaks paging.

How to count events since the last replay point:

* **A. From the loaded history and the new events (chosen).** Nothing extra is stored.
* **B. A counter in the snapshot metadata.** Must be kept in step with the stream for no gain.

## Loading

For a state with rules:

1. Read backwards from the end of the stream, page by page. The first event returned gives the stream version, whatever
   its type. Events appended after that don't matter: the append fails its version check, as today.
2. Stop at the newest replay point. The next page starts at the oldest revision returned minus one. Without a replay
   point, stop at revision zero or at an empty page.
3. Fold forward from the replay point, including it.

An event is a replay point if, after conversion by the event map, it's

* a business event declared with `ReplayFrom`, or
* a generated snapshot of the type declared with `Snapshot`.

Events older than the replay point aren't converted. Business events that cannot be deserialized or converted fail the
load, as they do now. A generated snapshot that cannot be converted is skipped with a warning, and the load goes on to an
older replay point.

**Generated snapshots** carry the `eventuous.snapshot` metadata key. All typed loads, including those of undeclared
states and the obsolete `StateStore`, skip marked events unless the state restores from them. The mark is checked before the
payload. The stores deserialize events before that and throw if they can't, so **old snapshot contracts must stay
registered**. An event of a snapshot type without the mark is a business event: it's folded, but it isn't a replay point.

States without rules keep reading forwards. Their version is the revision of the last event read, including skipped
snapshots. If only skipped snapshots are left in a truncated stream, the state is empty but the version is still that of the
stream. `LoadAggregate` ignores the version when there are no events, so that needs to change.

**History.** `Aggregate.Original` and the events given to functional handlers contain what was used to restore the state:
the replay point and the events after it. Domain logic that searches older events must use the state instead, so this has
to be prominent in the docs. `LoadFullHistory<TState>(stream)` and its ID overload ignore all replay points, skip
generated snapshots and return a `FoldedEventStream<TState>`.

**Truncated streams.** Without a replay point, the state is built from the events that are left, as today. This cannot be
reported as an error, because a KurrentDB stream that was deleted and created again also doesn't start at zero.

## Storing

After the existing check for amendments, commit decides if a snapshot is due. All of these must be true:

* The expected version of the append, after amendments, is exactly the version the state was loaded with, including
  `NoStream`. With `Any`, another writer could have changed the state.
* At least one business event follows the last replay point, counting loaded and new events.
* That number is `n` or more, or the new events include an `OrAfter` type.

`ReplayFrom` events reset the count at their own position, also inside the batch. The snapshot is created once from the
final state, converted by the event map, and added as the last event of **the same append**. Either everything is stored or
nothing is.

* `AmendEvent` and `AmendAppend` don't see the snapshot. Its metadata has only the mark.
* The mark is removed from the metadata of business events, also those of undeclared states, so copied metadata cannot turn
  one into a snapshot.
* `Result.Changes` and `Aggregate.Changes` have only business events. The global position in the result is that of the
  append, so it can be the snapshot's.
* If creating or converting the snapshot fails, the business events are stored without it and an error is logged. A broken
  snapshot must not block commands. The store serializes events as part of the append, so a snapshot that cannot be
  serialized or is too large fails the whole append.
* A command of a declared state that emits a snapshot type from the same store is rejected before anything is written.

`Store` and `AppendEvents` don't know the state type, so they never create snapshots and don't check for the mark or
the reserved types.

## Startup checks

Creating the catalog fails with `PersistenceConfigurationException` if

* the state has no `On<E>` for a `ReplayFrom` or `Snapshot` type;
* the snapshot type cannot be written, so it's neither writable in the event map nor registered in the type mapper;
* an `OrAfter` type is unknown to both, or is the snapshot type;
* the same type is used for both `ReplayFrom` and `Snapshot`;
* two states in one store share a snapshot type or its stored contract;
* a state handles or replays from the snapshot of another state in the same store;
* a state has two snapshots, `n` is less than 1, or `.InSameStream()` is missing.

## Backwards reads in the stores

SQL stores and `TieredEventReader` already read backwards as needed. The others:

* **In-memory store.** It fails when reading from the end, when a page is larger than the rest of the stream, and after
  truncation. Fix all three.
* **KurrentDB.** It resolves links when reading backwards, but not forwards, and returns the revision of the target event. That
  would give a wrong version. Stop resolving links backwards, so both directions return the same events.
* **Redis.** Not supported. `ReadEventsBackwards` will throw `NotSupportedException` with a clear message instead of
  `NotImplementedException`, so a state with rules fails on its first load.
* **Elasticsearch** (experimental). It takes a page without sorting first, so a page can miss the newest events. Sort the
  query in both directions.

## Changing a snapshot

Use a new stored contract when the shape or the meaning of the snapshot changes.

```csharp
m.Map<BalanceBroughtForward, BalanceV2>("account.balance.v2", ...);

// Either: old snapshots are skipped, and the state is rebuilt from an older replay point or from the start
m.Map<BalanceV1>("account.balance.v1");

// Or: old snapshots can be converted and stay usable
m.Read<BalanceV1, BalanceBroughtForward>("account.balance.v1", ...);
```

* A bug fix in the state can make old snapshots wrong without changing their shape. That also needs a new contract, which
  is then a copy of the record with another name.
* As for events, deploy the version that can read the new contract before the one that writes it.

## Subscriptions

Snapshots are ordinary events there: a subscription without a handler for them ignores them and moves its checkpoint. A
separate process needs their names registered, as for other events.

## Test helper

`Eventuous.Testing` gets `EnsureSameReplay<TState>(stream)` on a bound event reader. It loads the state with its rules and
with `LoadFullHistory`, and compares the state and the version. It compares with Shouldly's equivalence by default and
accepts a custom comparison. To check old snapshots, the test puts them in the stream.

The stream assertions of `CommandServiceFixture` leave generated snapshots out, so adding a rule doesn't break existing tests.

## Later: a snapshot store

Large snapshots may belong in blob storage, where they don't count towards the event size limit, can be deleted, and never
reach subscriptions. The price is a second write that isn't atomic with the events, and one more call per load. It needs
rules for failed writes, for a slow writer that would replace a newer snapshot, and for streams that were created again.

It fits next to `.InSameStream()`, for example as `.InStore<T>()`, with an interface that reads the latest snapshot and
writes one if it's newer. A separate stream can be one implementation. The triggers, the event map and `State.When` stay
the same, so adding it after 1.0 breaks nothing.

## Delivery

1. **`ReplayFrom`**: the declaration, backwards loading, `LoadFullHistory`, the test helper and the store fixes.
2. **`Snapshot`**: the declaration, storing, the mark and skipping, the reserved types and the fixture.

Then the docs site and the plugin, in their own repositories.

## Tests

Run through both kinds of command services and the direct functions, against the in-memory store, and the load tests against
all stores that read backwards, including the tiered reader.

* The replay point is the first, last or only event, sits on either side of a page boundary, or doesn't exist.
* Two states on one stream: one restores from a snapshot, the other counts all events, both see the same version.
* A command right after a snapshot, and one that loses to a concurrent writer, which leaves no snapshot.
* The count reaches and crosses `n`, and a replay point or an `OrAfter` event is at the start, middle or end of the batch.
* No snapshot with `Any`, an amended version, or no events. A snapshot on a new stream with `NoStream`.
* Old contracts skipped and converted, both mixed with new ones in one stream.
* A duplicate payment is still rejected after a restore, from #479.
* Only skipped snapshots left after truncation: the state is empty and the next command still succeeds.
* KurrentDB returns the same events and revisions in both directions for a stream with links.
* A failing snapshot function doesn't fail the command. A command that emits a snapshot type fails.
* Every startup check.
