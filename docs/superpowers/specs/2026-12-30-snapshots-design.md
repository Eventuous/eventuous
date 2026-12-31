# Replay points and snapshots in the same stream

Third part of the [declarative persistence design](../../plans/2026-12-26-declarative-persistence-design.md), after the
stores and command services (#646) and event maps in subscriptions (#671). It covers #168 and #468, and replaces #479.

## Why

Loading a state replays its whole stream, so long streams make every command slower. Snapshots are the last part of the
persistence rework that blocks 1.0.

## Goals

* A state can start from an existing business event (`ReplayFrom`) or from a generated snapshot (`Snapshot`).
* A load that starts from a replay point gives **the same state and the same stream version** as a full replay, so the
  next command has the same outcome. This assumes that the stream still has all its events, see
  [What the application must ensure](#what-the-application-must-ensure).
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
services.AddPersistence().Stream<AccountId>("Account", AccountEvents.Map, stream => {
    stream.For<AccountState>(state => {
        state.ReplayFrom<PeriodOpened>();

        state.Snapshot<BalanceBroughtForward>(s => new(s.Balance))
            .Every(100)
            .OrAfter<DayClosed>()
            .InSameStream();
    });
    stream.For<FraudDetectionState>();
});
```

It works the same with `AddPersistence(key)` and in `PersistenceCatalog.Create`. The rules are added as new overloads, the existing ones stay.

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

A page whose revisions don't go down is an error, so a faulty reader cannot cause an endless loop. If the stream
disappears after the first page, the load fails, also when a missing stream is allowed. The rules for backwards reads
(inclusive start, descending order, full pages until the first event is reached, an empty result before it) go into the
documentation of `IEventReader`. The tiered reader relies on full pages to know when the hot store has no more events.

**A replay point** is either

* an event without the snapshot mark, which the event map reads as a type declared with `ReplayFrom`, or
* an event with the mark, which the event map reads as the type declared with `Snapshot`.

If the map writes the snapshot type as another contract, an event stored as the snapshot type itself only counts when the map
has a reader for it. Otherwise, a snapshot from before the contract changed would still be used.

**The mark** is the `eventuous.snapshot` metadata key with **the ID of the event itself** as its value. Metadata copied to
another event therefore doesn't turn it into a snapshot. The value is a string in the `D` format, compared as a GUID, because
the metadata serializer doesn't support `Guid` and returns JSON elements. All typed loads, including those of undeclared states, skip
marked events unless the state restores from them. The obsolete `StateStore` and `LoadFullHistory` always skip them. An event of a
snapshot type without a valid mark is a business event: it's folded, but it isn't a replay point.

**Failures.** Events older than the replay point aren't converted. A business event that cannot be deserialized or converted
fails the load, as it does now. A marked snapshot that cannot be converted is skipped with a warning, and the load goes on
to an older replay point. If the state throws while it applies a snapshot, the load fails: that's a bug in the state. The
stores deserialize events before anything else and throw if they can't, so **old snapshot contracts must stay registered**.

States without rules keep reading forwards. Their version is the revision of the last event read, including skipped
snapshots. If only skipped snapshots are left in a truncated stream, the state is empty but the version is still that of
the stream. `LoadAggregate` ignores the version when there are no events, so that needs to change.

**History.** `Aggregate.Original` and the events given to functional handlers contain what was used to restore the state:
the replay point and the events after it. `LoadFullHistory<TState>(stream)` and its ID overload ignore all replay points,
skip generated snapshots and return a `FoldedEventStream<TState>`.

## Storing

The load remembers, internally, the state profile, the stream, the version and the number of business events since the
replay point. `FoldedEventStream` and `Aggregate` carry that to the commit, so nothing is derived from the history, which
user code can change.

A snapshot is created only if all of these are true:

* The state was loaded by a typed load from the same stream of the same declared store, or it's new and the append expects
  `NoStream`. Equal declarations in two stores aren't the same store.
* For an aggregate, all changes were made with `Apply`. After a `Load` by user code, `ClearChanges` or a direct `AddChange`,
  the state may not match the events, so there's no snapshot.
* The expected version of the append, after amendments, is exactly the loaded version. With `Any` or another version, the
  stream can have events that the state doesn't know.
* Only counting business events **after the last replay point**, in the stream and in the batch, there are `n` or more, or
  one from the batch has an `OrAfter` type.

So with `[DayClosed, PeriodOpened, Deposited]` and `OrAfter<DayClosed>`, `PeriodOpened` already covers the closed day, and
only the deposit counts.

The snapshot is created once from the final state, converted by the event map, and added as the last event of **the same
append**. Either everything is stored or nothing is.

* `AmendEvent` and `AmendAppend` don't see the snapshot. Its metadata has the mark, and what tracing adds to every event.
* The mark is removed from business events after amendments, also for undeclared states. Otherwise an amendment that copies
  both the ID and the metadata of a snapshot would hide the event.
* `Result.Changes` and `Aggregate.Changes` have only business events. The global position in the result is that of the
  append, so it can be the snapshot's.
* If the function fails, returns null or a derived type, or the conversion fails, the business events are stored without the
  snapshot and an error is logged. A broken snapshot must not block commands. The store serializes events as part of the
  append, so a snapshot that cannot be serialized or is too large fails the whole append.
* If the state has an identity (`State<T, TId>`) but no ID, because its stream is addressed by name, the function isn't called.
  It's handled as a failed function: an error is logged and only the events are stored. Otherwise a snapshot could be stored
  with an empty ID, and the state might not be able to load it.
* A declared state that emits a snapshot type of the same store, before or after conversion, is rejected before anything is
  written, with the same exception as for a changed payload.

`Store` and `AppendEvents` don't know the state type, so they never create snapshots and don't check for reserved types.

## What the application must ensure

These go into the docs, the first two prominently.

* **Domain logic uses the state, not old events.** `Booking.RecordPayment` in our own sample looks for a payment in `Current`,
  so it would accept a duplicate after a restore. `BookingState.HasPayment` works if the snapshot has the payment IDs.
* **Snapshots don't replace history.** If the events before a snapshot were removed, that snapshot can't be changed or
  ignored any more: the state would be built from what's left. Only remove events that no state or projection of the stream
  needs. In the example, `AccountState` can do without the events before `PeriodOpened`, but `FraudDetectionState` counts
  all deposits. Missing events can't be detected, because a KurrentDB stream that was deleted and created again also doesn't start at zero.
* **Events are immutable and survive a round trip.** The snapshot is made from the events in memory.
* **An archive has only the current stream.** With a tiered store, a stream that is deleted and created again must not find
  its old events in the archive. Forward reads have the same limit today. Whatever copies events to the archive must keep
  their IDs and metadata, or snapshots turn into business events.

## Startup checks

Creating the catalog fails with one `PersistenceConfigurationException`, which has all the issues found, not only the first one.
Declaration calls record issues instead of throwing. It fails if

* the state has no `On<E>` for a `ReplayFrom` or `Snapshot` type;
* a snapshot or `OrAfter` type cannot be written. It must have a writer in the event map, or be unknown to the map and
  registered in the type mapper;
* an `OrAfter` type is the snapshot type;
* the same type is used for both `ReplayFrom` and `Snapshot`;
* two states in one store share a snapshot type or its stored contract;
* another event map in the same store uses the stored contract of a snapshot for a different type, or stores another event as
  the snapshot type;
* an `OrAfter` type is used for the snapshot of any state in the same store;
* a state handles or replays from the snapshot of another state in the same store;
* a state has two snapshots, `n` is less than 1, or `.InSameStream()` is missing.

## Backwards reads in the stores

The SQL stores already read backwards as needed. The others:

* **Tiered reader.** It reads the archive before it returns the hot events of the same page, so an unavailable archive fails a
  load that doesn't need it. Read the archive only after the hot events are consumed.
* **In-memory store.** It fails when reading from the end, when a page is larger than the rest of the stream, and after
  truncation. Fix all three.
* **KurrentDB.** It resolves links when reading backwards, but not forwards, and returns the revision of the target event. That
  would give a wrong version. Stop resolving links backwards, so both directions return the same events. As today,
  appending to a stream that ends with a link or a system event fails its version check.
* **Redis.** Not supported. `ReadEventsBackwards` will throw `NotSupportedException` with a clear message instead of
  `NotImplementedException`, so a state with rules fails on its first load.
* **Elasticsearch** (experimental). It takes a page without sorting first, so a page can miss the newest events. Sort the
  query in both directions, so it works as an archive. It has no version check when appending, so it's not supported as the store
  that snapshots are written to.

**SQL Server** has a separate problem with writes: the procedure numbers the events of a batch without a defined order. A
snapshot stored before the last event of its batch would give a wrong state. This already concerns business events, so it's
fixed in its own PR before `Snapshot`.

## Changing a snapshot

Use a new stored contract when the shape or the meaning of the snapshot changes.

```csharp
m.Map<BalanceBroughtForward, BalanceV2>("account.balance.v2", ...);

// Either: old snapshots are skipped, and the state is rebuilt from an older replay point or from the start
m.Map<BalanceV1>("account.balance.v1");

// Or: old snapshots can be converted and stay usable
m.Read<BalanceV1, BalanceBroughtForward>("account.balance.v1", ...);
```

* If the first version was stored without a separate contract, as `Map<BalanceBroughtForward>("account.balance.v1")`, the new
  one needs a new record too. The old name is then registered with `[EventType]` or `AddType`.
* If the old contract was also used for business events, for example for opening balances before snapshots were introduced, the
  state must keep handling it. With `Map<BalanceV1>`, add `On<BalanceV1>`: marked events are still skipped.
* A bug fix in the state can make old snapshots wrong without changing their shape. That also needs a new contract, which
  is then a copy of the record with another name.
* As for events, deploy the version that can read the new contract before the one that writes it.

## Subscriptions

Snapshots are ordinary events there: a subscription without a handler for them ignores them and moves its checkpoint. A
separate process needs their names registered, as for other events. With `UseEventMap`, a snapshot that cannot be converted
is a handling failure, like any other event.

## Test helper

`Eventuous.Testing` gets `EnsureSameReplay<TState>(stream)` on a bound event reader. It loads the state with its rules and
with `LoadFullHistory`, and compares the state and the version. It fails if the first load didn't start from a replay point,
since it would prove nothing. It compares with Shouldly's equivalence by default and accepts a custom comparison. To
check old snapshots, the test puts them in the stream.

In `CommandServiceFixture`, `FullStreamEventsAre` and `NewStreamEventsAre` leave generated snapshots out, so adding a rule
doesn't break existing tests. `StreamIs` still gets everything.

## Later: a snapshot store

Large snapshots may belong in blob storage, where they don't count towards the event size limit, can be deleted, and never
reach subscriptions. The price is a second write that isn't atomic with the events, and one more call per load. It needs
rules for failed writes, for a slow writer that would replace a newer snapshot, and for streams that were created again.

It fits next to `.InSameStream()`, for example as `.InStore<T>()`, with an interface that reads the latest snapshot and
writes one if it's newer. A separate stream can be one implementation. The triggers, the event map and `State.When` stay
the same, so adding it after 1.0 breaks nothing.

Outside the stream, a snapshot must record the revision of the last event it includes, and that event's ID. In the same
stream its own position says this: the append is atomic and checks the version, so the snapshot includes everything before
it. A load from another place reads the snapshot first, and then the stream forwards from the recorded revision:

* The first event must have the recorded ID. It's already in the snapshot, so it isn't folded. If it's missing or has
  another ID, the stream was truncated or created again, and the snapshot isn't used.
* The version is the revision of the last event read. Without newer events, that's the recorded revision.

## Delivery

1. **`ReplayFrom`**: the declaration, backwards loading, `LoadFullHistory`, the test helper and the store fixes.
2. **SQL Server**: keep the order of events in a batch.
3. **`Snapshot`**: the declaration, storing, the mark and skipping, the reserved types and the fixture.

Then the docs site and the plugin, in their own repositories.

## Tests

Run through both kinds of command services and the direct functions, against the in-memory store, and the load tests against
all stores that read backwards, including the tiered reader.

* The replay point is the first, last or only event, sits on either side of a page boundary, or doesn't exist.
* A page with only skipped snapshots, a stream that doesn't start at zero, and one that disappears between pages.
* Two states on one stream: one restores from a snapshot, the other counts all events, both see the same version.
* A command right after a snapshot, and one that loses to a concurrent writer, which leaves no snapshot.
* The count reaches and crosses `n`, and a replay point or an `OrAfter` event is at the start, middle or end of the batch.
* No snapshot with `Any`, an amended version, no events, an aggregate loaded by user code or from another stream, or
  from the same stream name in another store, with cleared changes or a direct `AddChange`. A snapshot on a new stream with `NoStream`.
* Copied metadata doesn't hide a business event, also when the ID is copied too. A real mark is recognized after a round trip
  through the real stores.
* Marked and unmarked events of the same old contract in one stream.
* Old contracts skipped and converted, both mixed with new ones in one stream. Also when the old one is the snapshot type.
* A duplicate payment is still rejected after a restore, from #479, in both kinds of services. The aggregate must check the
  state for that.
* The snapshot is the last event of a large batch in all stores, and a hot replay point works with a failing archive.
* Only skipped snapshots left after truncation: the state is empty and the next command still succeeds.
* KurrentDB returns the same events and revisions in both directions for a stream with links.
* A failing snapshot function doesn't fail the command. A command that emits a snapshot type fails.
* Every startup check.
