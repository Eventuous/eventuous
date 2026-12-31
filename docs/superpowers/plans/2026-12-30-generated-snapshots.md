# Generated Snapshots Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a declared state store a snapshot in its own stream, in the same append as the events, and load from it.

**Architecture:** `StateBuilder<TState>` gets `Snapshot<E>(...)`, which adds a `SnapshotRule` to `StateProfile`. A snapshot is an ordinary stored event with a mark in its metadata. `TypedPersistence.Load` treats a marked snapshot of the state as a replay point, and all typed loads skip other marked events. Loads remember where the state came from (`LoadOrigin`), and `TypedPersistence.Commit` uses that to decide if a snapshot is due and safe.

**Tech Stack:** .NET 10/11, C# preview, TUnit, Shouldly (in `Eventuous.Testing`), Testcontainers.

**Spec:** `docs/superpowers/specs/2026-12-30-snapshots-design.md`. `ReplayFrom` is done (#675). The SQL Server append order is done in another session. This plan covers item 3 of "Delivery".

## Global Constraints

- **Merge only after the SQL Server append order fix is in `dev`.** Until then a snapshot can be stored before the last event of its batch there.
- A state without rules loads and stores as it does today, except that marked events are skipped.
- Existing public signatures stay.
- A snapshot must never fail a command, except when the store cannot serialize or append it.
- Every `await` in library code has `.NoContext()`; none in tests.
- Public members get XML docs. The code must stay AOT-compatible: no new reflection.
- New parameters and record members go second from last. Multi-line lists end with a trailing comma where C# allows it.
- Build with `rtk proxy dotnet build <project>`. Run tests with `rtk proxy dotnet test --project <dir> -f net10.0 -- --treenode-filter "/*/*/<Class>/*"`. Never use `--filter`, it runs no tests.
- SQL Server tests are excluded on macOS: build them, CI runs them.
- Never commit `.mcp.json`. Commit messages end with `Co-Authored-By: Claude Opus 5.6 <noreply@anthropic.com>`.

## Review Focus

- The rule is added to a state that already has long streams: the first command that stores events also stores a snapshot, and the next load reads only from there (Task 4).
- The snapshot function uses `state.Id`: it's set in both kinds of services and in `StoreAggregate` when the state is used by ID. By stream name, no snapshot is stored (Task 4).
- The rule is removed again, but the state still handles the snapshot type: the marked events are skipped and the state is still right (Task 3).
- An amendment gives all events the same `Metadata` instance, with a copied mark: every event loses the mark, and the caller's dictionary isn't changed (Task 5).
- The newest snapshot cannot be converted, but an older one can: the state is loaded from the older one, and all the events in between are counted for the next snapshot (Task 3).

## Files

All in `src/Core/src/Eventuous.Persistence` unless stated otherwise.

| File | Responsibility |
|---|---|
| `src/Core/src/Eventuous.Shared/Meta/MetaTags.cs` | `Snapshot` key |
| `Declarations/SnapshotMark.cs` (new) | Create, recognize and remove the mark |
| `Declarations/SnapshotRule.cs` (new) | Rule in the profile, when it's due, and creating the event |
| `Declarations/SnapshotBuilder.cs` (new) | Public builder: `Every`, `OrAfter`, `InSameStream` |
| `Declarations/StateBuilder.cs`, `PersistenceCatalogBuilder.cs`, `PersistenceCatalog.cs` | Declaration, startup checks, profile |
| `Declarations/LoadOrigin.cs` (new) | Where a state was loaded from |
| `Declarations/TypedPersistence.cs` | Load from snapshots, skip others, commit |
| `StateStore/*.cs`, `AggregateStore/AggregatePersistenceExtensions.cs` | Carry the origin |
| `src/Core/src/Eventuous.Domain/Aggregate.cs` | Knows if its state matches its events |
| `src/Core/src/Eventuous.Application/*/CommandService.cs` | Pass the state and origin to the commit |
| `src/Testing/src/Eventuous.Testing/CommandServiceFixture.cs` | Leave snapshots out |

Not in this plan: the experimental Spyglass generator folds all the payloads of a stream itself, so it also folds snapshots. It needs its own change.

Also not in this plan: snapshots outside the stream. They need the revision they were taken at, see "Later: a snapshot store" in the spec. In the same stream, the position of the snapshot is that revision.

## Examples

What the result looks like for a user. The tasks and tests must match these.

**1. Declare a snapshot.** The snapshot is a domain event with its own stored contract, and the state handles it like any other event.

```csharp
public record BalanceBroughtForward(Money Balance);  // domain

public record BalanceV1(decimal Amount);             // stored

public record AccountState : State<AccountState> {
    public Money Balance { get; private init; } = new(0);

    public AccountState() {
        On<Deposited>((s, e) => s with { Balance = s.Balance + e.Amount });
        On<PeriodOpened>((s, e) => s with { Balance = new(e.OpeningAmount) });
        On<BalanceBroughtForward>((s, e) => s with { Balance = e.Balance });
    }
}

var map = EventMap.Create(m => {
    // Deposited, PeriodOpened and DayClosed are mapped as before
    m.Map<BalanceBroughtForward, BalanceV1>("account.balance.v1", e => new(e.Balance.Value), e => new(new Money(e.Amount)));
});

services.AddPersistence().Stream<AccountId>("Account", map, stream => stream
    .For<AccountState>(state => state
        .ReplayFrom<PeriodOpened>()
        .Snapshot<BalanceBroughtForward>(s => new(s.Balance))
        .Every(3)            // small for the example, usually hundreds
        .OrAfter<DayClosed>()
        .InSameStream()
    )
);
```

Command services and `LoadState`, `LoadAggregate` and `StoreAggregate` calls don't change.

**2. What is stored.** One command per business event, with the rule above:

| Revision | Event | Events since the replay point | |
|---|---|---|---|
| 0 | `PeriodOpened(100)` | 0 | Replay point |
| 1 | `Deposited(10)` | 1 | |
| 2 | `Deposited(10)` | 2 | |
| 3 | `Deposited(10)` | 3 | `Every(3)` is reached |
| 4 | `BalanceV1(130)`, marked | 0 | Same append as revision 3 |
| 5 | `Deposited(5)` | 1 | Loaded from revision 4 |
| 6 | `DayClosed` | 2 | `OrAfter<DayClosed>` |
| 7 | `BalanceV1(135)`, marked | 0 | Same append as revision 6 |

The snapshot at revision 4 has this in its metadata, where the value is its own event ID:

```json
{ "eventuous.snapshot": "0b8f8f0e-3f0c-4f0e-9a55-0d7f5b1c2a11" }
```

The next load gives balance 135, version 7, and `[BalanceBroughtForward(135)]` as its events. `LoadFullHistory` gives the same balance and version from the six business events.

**3. Use the state in domain logic.** After a load from a snapshot, older events aren't there.

```csharp
// Wrong: misses payments from before the snapshot
bool HasPaymentRecord(string paymentId) => Current.OfType<BookingPaymentRegistered>().Any(x => x.PaymentId == paymentId);

// Right: the state has them, and the snapshot must include them
bool HasPaymentRecord(string paymentId) => State.HasPayment(paymentId);
```

**4. Change the snapshot.** A changed snapshot gets a new contract, and the old one stays registered.

```csharp
m.Map<BalanceBroughtForward, BalanceV2>("account.balance.v2", e => new(e.Balance.Value, "EUR"), e => new(new Money(e.Amount)));

// Either: skip old snapshots, and replay from an older replay point or from the start
m.Map<BalanceV1>("account.balance.v1");

// Or: convert old snapshots, so they stay usable
m.Read<BalanceV1, BalanceBroughtForward>("account.balance.v1", e => new(new Money(e.Amount)));
```

**5. Check that a snapshot is complete.** The helper compares a load from the snapshot with a full replay, so it finds a field that the snapshot forgot.

```csharp
await store.EnsureSameReplay<AccountState>(new StreamName("Account-1"), cancellationToken: cancellationToken);
```

---

### Task 1: The mark, and skipping marked events

**Files:**
- Create: `Declarations/SnapshotMark.cs`
- Modify: `src/Core/src/Eventuous.Shared/Meta/MetaTags.cs`, `Declarations/TypedPersistence.cs` (`LoadAll`), `StateStore/StateStore.cs`, `AggregateStore/AggregatePersistenceExtensions.cs` (`Load`)
- Test: `src/Core/test/Eventuous.Tests/SnapshotTests.cs` (new)

**Interfaces:**
- Produces:

```csharp
// MetaTags
public const string Snapshot = $"{Prefix}.snapshot";

static class SnapshotMark {
    // New event with a new ID, and that ID in the "D" format as the mark
    public static NewStreamEvent CreateEvent(object stored);
    // The value is read with GetString and compared as a GUID, since stores return JSON elements
    public static bool IsSnapshot(StreamEvent evt);
    // Returns the same event if there's no mark, otherwise one with a copy of the metadata
    public static NewStreamEvent Remove(NewStreamEvent evt);
}
```

- [ ] **Step 1: Write the failing tests.** Marked events are seeded with `SnapshotMark.CreateEvent`, on the raw store.
  - `ShouldRecognizeMark`: true for a string in the `D` format, an upper-case one, and a `JsonElement`. False for no metadata key, another ID, and `"true"`.
  - `ShouldSkipSnapshotsOfUndeclaredState`: `Deposited(10)`, marked `BalanceBroughtForward(100)`, `Deposited(5)` on an unbound store. `LoadState` gives balance 15 and version 2, with two events. The same with `LoadAggregate`, `LoadFullHistory` and the obsolete `StateStore`.
  - `ShouldFoldUnmarkedSnapshotType`: the same without a mark gives balance 105, as today.
  - `ShouldKeepVersionWithOnlySnapshots`: only a marked event left after truncation at revision 1. Empty state and version 1, for `LoadState` and `LoadAggregate` (`OriginalVersion` 1), and `StoreAggregate` of a new deposit succeeds.
- [ ] **Step 2: Run them.** Expected: build errors, then the skipping tests FAIL.
- [ ] **Step 3: Implement.** `LoadAll` leaves out marked events, but takes the version from the last event read. The aggregate `Load` returns the new aggregate only if the version is `NoStream`, not when there are no events.
- [ ] **Step 4: Run** the whole `Eventuous.Tests` project. Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): skip generated snapshots when loading states`.

### Task 2: Declaration and startup checks

**Files:**
- Create: `Declarations/SnapshotBuilder.cs`, `Declarations/SnapshotRule.cs`
- Modify: `Declarations/StateBuilder.cs`, `PersistenceCatalogBuilder.cs`, `PersistenceCatalog.cs`, `src/Core/src/Eventuous.Serialization/EventMap/EventMap.cs`
- Test: `src/Core/test/Eventuous.Tests/PersistenceCatalogTests.cs`

**Interfaces:**
- Produces:

```csharp
// StateBuilder<TState>
public SnapshotBuilder<TState> Snapshot<TEvent>(Func<TState, TEvent> create) where TEvent : class;

public sealed class SnapshotBuilder<TState> where TState : State<TState>, new() {
    public SnapshotBuilder<TState> Every(int events);
    public SnapshotBuilder<TState> OrAfter<TEvent>() where TEvent : class;
    public StateBuilder<TState> InSameStream();
}

sealed record SnapshotRule(Type EventType, int Every, FrozenSet<Type> OrAfter, Func<object, object?> Create);

// ReservedTypes: snapshot types and their stored contracts of all the states in the store
sealed record StateProfile(
    Type            StateType,
    Type?           IdType,
    FrozenSet<Type> ReplayFrom,
    SnapshotRule?   Snapshot,
    FrozenSet<Type> ReservedTypes,
    EventMap        Events
) {
    public bool HasReplayPoints => ReplayFrom.Count > 0 || Snapshot != null;
}

// EventMap: the written contract, or null if the map has no writer for the type
internal Type? GetStoredType(Type domainType);
```

- [ ] **Step 1: Write the failing tests.** `ShouldKeepSnapshotRule` checks the profile for `Snapshot<BalanceBroughtForward>(s => new(s.Balance)).Every(100).OrAfter<DayClosed>().InSameStream()`, with `ReservedTypes` `{BalanceBroughtForward, BalanceV1}` also on the other states of the store, and not in another store. It covers `For` and `State`. Then one test per check, each expecting `PersistenceConfigurationException` with the state and event type in the message:
  - no `On<E>` for the snapshot type; a second snapshot; `Every(0)`; `Every` missing; `InSameStream` missing;
  - the snapshot or an `OrAfter` type has only a reader in the map, or is unknown to both the map and the type mapper;
  - an `OrAfter` type is the snapshot type; the same type in `ReplayFrom` and `Snapshot`, in either order;
  - two states in one store share the snapshot type, or two maps give their snapshots the same contract;
  - another map in the store reads the snapshot's contract as a different type;
  - another state in the store handles, or replays from, the snapshot type or its stored contract;
  - `ShouldAllowSameSnapshotInAnotherStore`: the same declaration in two stores is valid.
  - Rules added after the catalog is created are rejected, as for `ReplayFrom`.
- [ ] **Step 2: Run them.** Expected: build error.
- [ ] **Step 3: Implement.** Checks that need only the one call throw from it. Those that need the whole store run in `LogicalStoreBuilder.Build`, after `EnsureCanHandle`. `DeclaredState` holds the mutable rules until then.
- [ ] **Step 4: Run** `PersistenceCatalogTests` and the `Eventuous.Tests.DependencyInjection` project. Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): declare snapshots of a state`.

### Task 3: Load from a snapshot

**Files:**
- Modify: `Declarations/TypedPersistence.cs`, `Diagnostics/PersistenceEventSource.cs`
- Test: `src/Core/test/Eventuous.Tests/SnapshotTests.cs`

**Interfaces:**
- Consumes: `SnapshotMark` (Task 1), `StateProfile.Snapshot`, `EventMap.GetStoredType` (Task 2).
- Produces: `readonly record struct LoadedEvents(ExpectedStreamVersion Version, bool FromReplayPoint, int SinceReplayPoint, object[] Events)`. `SinceReplayPoint` counts business events after the replay point, or all of them without one. Skipped snapshots and the replay point itself don't count.

In the backwards loop, each event is handled like this:

```
if marked:
    if profile has no snapshot, or the event isn't restorable: skip it
    try convert; on EventMappingException: log a warning and skip it
    add it, found, stop
else:
    convert (a missing payload or a failed conversion fails the load, as now)
    add it; if its type is in ReplayFrom: found, stop; otherwise SinceReplayPoint++

restorable = payload is not null
         and (Events.GetDomainType(payloadType) ?? (Events.CanWrite(E) ? null : payloadType)) == E
```

The last line is the rule from the spec: when the map writes `E` as another contract, an event stored as `E` itself counts only if the map has a reader for it.

- [ ] **Step 1: Write the failing tests.** The state is `AccountState` with `Snapshot<BalanceBroughtForward>`, unless stated otherwise.
  - `ShouldLoadFromSnapshot`: 10, 15, marked balance 25, 5. Balance 30, version 3, `Events` is `[BalanceBroughtForward(25), Deposited(5)]`, with `LoadState` and `LoadAggregate`, by ID and by stream.
  - `ShouldNotUseUnmarkedEventAsReplayPoint`: the same without a mark reads the whole stream and still folds the event.
  - `ShouldSkipSnapshotOfAnotherState`: `FraudDetectionState` on the same stream counts 3 deposits and has version 3.
  - `ShouldSkipSnapshotsAfterRuleIsRemoved`: a catalog without the rule. Balance 30 from a full replay, three events.
  - `ShouldUseNewestReplayPoint`: `ReplayFrom<PeriodOpened>` and a snapshot in the same stream, each of them the newest once.
  - `ShouldSkipOldContract`: `Map<Balance, BalanceV2>` with `Map<BalanceV1>`. A marked `BalanceV1` newer than a marked `BalanceV2` is skipped, and the state is built from the `BalanceV2`.
  - `ShouldConvertOldContract`: the same with `Read<BalanceV1, Balance>` uses the `BalanceV1`.
  - `ShouldSkipSnapshotStoredWithoutContract`: the map writes `BalanceV1`, and a marked `BalanceBroughtForward` payload is skipped.
  - `ShouldFoldUnmarkedOldContract`: a state with `On<BalanceV1>` folds the unmarked one and skips the marked one in the same stream.
  - `ShouldSkipSnapshotThatCannotBeConverted`: the newest one has a converter that throws, the older one loads. A null payload is skipped too. A test `EventListener` gets one warning.
  - `ShouldFailWhenStateRejectsSnapshot`: the state throws in `On<BalanceBroughtForward>`. The load throws the same exception.
  - `ShouldSkipPageOfSnapshots`: `PeriodOpened(25)` and then 501 marked events of another state's snapshot type, with `ReplayFrom<PeriodOpened>`. Balance 25 and version 501.
  - `ShouldCompareSnapshotWithFullHistory`: `EnsureSameReplay` accepts a right snapshot and reports a wrong one.
- [ ] **Step 2: Run them.** Expected: the tests that start from a snapshot FAIL.
- [ ] **Step 3: Implement.** Use the backwards load if `profile.HasReplayPoints`. Add `SnapshotSkipped` (ID 8, warning) to the event source.
- [ ] **Step 4: Run** the whole `Eventuous.Tests` project. Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): load states from generated snapshots`.

### Task 4: Create snapshots

**Files:**
- Create: `Declarations/LoadOrigin.cs`
- Modify: `Declarations/SnapshotRule.cs`, `TypedPersistence.cs` (`Commit`), `PersistenceEventSource.cs`, `StateStore/FoldedEventStream.cs`, `StateStoreFunctions.cs`, `AggregatePersistenceExtensions.cs`, `src/Core/src/Eventuous.Domain/Aggregate.cs`, both `CommandService.cs`
- Test: `src/Core/test/Eventuous.Tests/SnapshotTests.cs`, `src/Core/test/Eventuous.Tests.Application/SnapshotServiceTests.cs` (new)

**Interfaces:**
- Consumes: `LoadedEvents.SinceReplayPoint` (Task 3).
- Produces:

```csharp
// Target of the load, the version it returned, and the business events since the replay point
sealed record LoadOrigin(PersistenceTarget Target, ExpectedStreamVersion Version, int SinceReplayPoint) {
    public static LoadOrigin New(PersistenceTarget target) => new(target, ExpectedStreamVersion.NoStream, 0);
}

// The final state and where it started. Null when the state may not match the events.
readonly record struct SnapshotSource(LoadOrigin Origin, object State);

// Commit gets a new parameter before the cancellation token
Task<AppendEventsResult> Commit(..., NewStreamEvent[] events, SnapshotSource? snapshotSource, CancellationToken cancellationToken);

// FoldedEventStream<T>
internal LoadOrigin? Origin { get; init; }

// Aggregate<T>, visible to Eventuous.Persistence only
internal object? Origin { get; private set; }
internal bool StateMatchesChanges { get; private set; } = true;
internal void Restore(long version, IEnumerable<object> events, object origin);

// AggregatePersistenceExtensions
internal static SnapshotSource? GetSnapshotSource<TState>(this Aggregate<TState> aggregate, PersistenceTarget target);
```

`Aggregate`: `Load`, `ClearChanges` and a direct `AddChange` set `StateMatchesChanges` to false, and `Load` also clears `Origin`. `Apply` adds to the list without going through `AddChange`. `Restore` calls `Load`, then sets the origin and sets the flag to true if there are no changes yet.

`GetSnapshotSource` returns null if the flag is false. Without an origin, the aggregate is new if `OriginalVersion` is -1, and gets `LoadOrigin.New(target)`. The functional service uses `loadedState.Origin`, or `LoadOrigin.New(target)` for `ExpectedState.New`.

A snapshot is added when all of these are true:

```
profile.Snapshot is { } rule
source is not null
ReferenceEquals(source.Origin.Target.Profile, profile)   // same declared store of the same catalog
source.Origin.Target.Stream == target.Stream
source.Origin.Version == expectedVersion                 // after amendments; Any never matches
rule.IsDue(source.Origin.SinceReplayPoint, facts, profile.ReplayFrom)
```

```
IsDue: count = sinceReplayPoint; after = false
       for each fact: if its type is in ReplayFrom: count = 0, after = false
                      else: count++, after |= OrAfter contains its type
       return count >= Every or after
```

`StateProfile` is a record, so compare it by reference: two stores with the same declaration have equal profiles.

- [ ] **Step 1: Write the failing tests** in `SnapshotServiceTests`, for both kinds of services, plus `StoreAggregate` where it says so. The rule is `Every(3).OrAfter<DayClosed>()` with `ReplayFrom<PeriodOpened>()`.
  - `ShouldStoreSnapshotWithEvents`: two deposits in the stream, one more by command. The stream has 4 events, the last one is a marked `BalanceV1` with the final balance, written by one append. `Result.Changes` has only the deposit. The next command loads from the snapshot, reading one page. Also with `StoreAggregate`, by ID and by stream.
  - `ShouldStoreSnapshotForExistingLongStream`: 1200 deposits without snapshots, then two commands: the first one stores a snapshot, the second one gets only the snapshot as history.
  - `ShouldCountEventsSinceReplayPoint`, with arguments for the seed, the batch and the expected result: below, at and above 3; crossing it within a batch; `PeriodOpened` first, in the middle and last in the batch; `[DayClosed]`; `[DayClosed, PeriodOpened, Deposited]` gives none; `[PeriodOpened, DayClosed]` gives one.
  - `ShouldStoreSnapshotOnNewStream`: three events in the first command, with `ExpectedState.New` and `Any`.
  - `ShouldStoreStreamFromExample`: runs the commands of example 2 and compares the whole stream, the next load and `LoadFullHistory` with it.
  - `ShouldNotStoreSnapshotWithAmendedVersion`: `AmendAppend` sets `Any`. The event is stored without a snapshot.
  - `ShouldNotStoreSnapshotWithoutEvents`: the handler returns nothing, and nothing is written.
  - `ShouldNotStoreSnapshotOfUnknownState`: with `StoreAggregate`, an aggregate loaded with `Load` by user code, loaded from another stream, loaded from the same stream name in another store with the same declaration, with `ClearChanges` before new events, and with a direct `AddChange`. The business events are stored.
  - `ShouldLeaveNoSnapshotOnConflict`: another writer appends between load and commit. The command fails and the stream has no marked event.
  - `ShouldGiveIdToSnapshotFunction`: a state with an ID, whose snapshot has the ID in it.
  - `ShouldStoreEventsWhenSnapshotFails`: the function throws, returns null, returns a derived type, and the converter throws. The command succeeds, only business events are stored, and an `EventListener` gets one error each.
  - `ShouldHideSnapshotFromAmendments`: `AmendEvent` and `AmendAppend` see one event.
- [ ] **Step 2: Run them.** Expected: build error, then FAIL.
- [ ] **Step 3: Implement.** The snapshot is created after the business events are converted, and appended last. Creating it catches every exception and logs `UnableToCreateSnapshot` (ID 9, error).
- [ ] **Step 4: Run** the `Eventuous.Tests` and `Eventuous.Tests.Application` projects. Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): store snapshots with the events`.

### Task 5: Protect the mark and the snapshot types

**Files:**
- Modify: `Declarations/TypedPersistence.cs` (`Commit`)
- Test: `SnapshotServiceTests.cs`

**Interfaces:**
- Consumes: `SnapshotMark.Remove` (Task 1), `StateProfile.ReservedTypes` (Task 2).

- [ ] **Step 1: Write the failing tests**, for both kinds of services.
  - `ShouldRemoveCopiedMark`: `AmendEvent` returns every event with the ID and the one `Metadata` instance of a stored snapshot. The event is stored without the mark, the other metadata stays, the caller's dictionary still has the mark, and the next load folds the event. Also for an undeclared state, and with `StoreAggregate`.
  - `ShouldRejectSnapshotTypeFromHandler`: emits `BalanceBroughtForward`, also from a service of `FraudDetectionState` in the same store. Expected: `InvalidOperationException`, nothing written.
  - `ShouldRejectSnapshotContractFromHandler`: a state in the same store, whose own map doesn't know `BalanceV1`, emits it. The same exception.
- [ ] **Step 2: Run them.** Expected: FAIL.
- [ ] **Step 3: Implement** in `Commit`: check the type of each fact before the conversion and of each stored event after it, before anything is written. Remove the mark from all business events, also without a profile.
- [ ] **Step 4: Run** both projects again. Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): reserve snapshot types and marks`.

### Task 6: Test fixture and the Booking model

**Files:**
- Modify: `src/Testing/src/Eventuous.Testing/CommandServiceFixture.cs`, `test/Eventuous.Sut.Domain/Booking.cs`
- Test: `SnapshotServiceTests.cs`

- [ ] **Step 1: Write the failing tests.**
  - `ShouldLeaveSnapshotsOutOfFixture`: a command that also stores a snapshot. `FullStreamEventsAre` and `NewStreamEventsAre` pass with business events only, and `StreamIs` gets the snapshot too.
  - `ShouldRejectDuplicatePaymentAfterSnapshot`: a booking state with a snapshot that has the payment IDs, in both kinds of services. Recording the same payment again gives no changes. The aggregate looks for the payment in `Current` today, so this FAILS for it.
- [ ] **Step 2: Run them.** Expected: FAIL as described.
- [ ] **Step 3: Implement.** The fixture leaves out events with a valid mark. `Booking.HasPaymentRecord` uses `State.HasPayment`. The shared `BookingState` gets `On<BookingSnapshot>`, and `BookingSnapshot(decimal Price, decimal AmountPaid, BookingPaymentRegistered[] Payments)` goes into `BookingEvents`.
- [ ] **Step 4: Run** the `Eventuous.Tests` and `Eventuous.Tests.Application` projects. Expected: PASS.
- [ ] **Step 5: Commit** `feat(testing): leave generated snapshots out of fixture checks`.

### Task 7: Real stores, docs and the final check

**Files:**
- Modify: `src/Core/test/Eventuous.Tests.Persistence.Base/Store/ReplayFrom.cs`, `TieredStoreTests.cs`
- Modify: XML docs of `Snapshot`, `Every`, `OrAfter`, `InSameStream`, `LoadState`, `LoadAggregate`, `StoreAggregate`, `LoadFullHistory`

- [ ] **Step 1: Write the store tests**, which run in all the stores.
  - `ShouldLoadFromStoredSnapshot`: `StoreAggregate` with 600 deposits in one batch and `Every(500)`. The marked event is the last one, at revision 600. `LoadState` starts from it, `EnsureSameReplay` passes, and `FraudDetectionState` counts 600 deposits with the same version.
  - `ShouldNotUseCopiedMark`: an event with the metadata of a stored snapshot, but its own ID, is folded.
  - `Should_load_from_snapshot_in_hot_store` in the tiered tests: the hot store is truncated at the snapshot. Also with the snapshot only in the archive, copied with its ID and metadata.
- [ ] **Step 2: Run them** for Sqlite, Postgres and KurrentDB. Build SQL Server. Expected: PASS. On SQL Server, the first one relies on the append order fix.
- [ ] **Step 3: Document.** `Snapshot` gets an `<example>` with the declaration from example 1. `Snapshot` says that domain logic must use the state, that old contracts must stay registered, that a changed snapshot needs a new contract, and that snapshots don't replace history. `StoreAggregate` and the result docs say that the position and next version include the snapshot.
- [ ] **Step 4: Check everything.** Build the solution. Run Core, Application, DependencyInjection, Subscriptions, analyzers, Sqlite, Postgres, KurrentDB and Redis tests on net10.0 and net11.0, split into several runs. Run `rtk proxy dotnet format style Eventuous.slnx --verify-no-changes --severity warn`. Expected: all pass, no new warnings.
- [ ] **Step 5: Commit** `test(persistence): use snapshots in all stores`.
