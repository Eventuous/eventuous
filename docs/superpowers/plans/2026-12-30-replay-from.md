# ReplayFrom Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a declared state start its replay from an existing business event, by reading the stream backwards.

**Architecture:** `For<TState>` and `State<TState>` get an overload that collects rules in a `StateBuilder<TState>`; the rules become part of `StateProfile`. `TypedPersistence.Load` reads backwards to the newest replay point when the profile has rules, and forwards otherwise. The callers don't change. The stores are fixed first, because their backwards reads aren't reliable enough today.

**Tech Stack:** .NET 10/11, C# preview, TUnit, Shouldly (in `Eventuous.Testing`), Testcontainers.

**Spec:** `docs/superpowers/specs/2026-12-30-snapshots-design.md`. This plan covers only the first item of its "Delivery" section. Everything about `Snapshot`, the mark, `CommandServiceFixture`, the changes in `Commit` and the SQL Server append order belongs to later PRs.

## Global Constraints

- A state without rules loads as it does today: same reads, same order, same exceptions.
- A state with rules reads backwards, and the version is the revision of the first event returned.
- Existing public signatures stay; rules come as new overloads.
- Every `await` in library code has `.NoContext()`; none in tests.
- Public members get XML docs. The code must stay AOT-compatible: no new reflection.
- New parameters and record members go second from last. Multi-line lists end with a trailing comma where C# allows it.
- Build with `rtk proxy dotnet build <project>`. Run tests with `rtk proxy dotnet test --project <dir> -f net10.0 -- --treenode-filter "/*/*/<Class>/*"`. Never use `--filter`, it runs no tests.
- SQL Server tests don't run on macOS: build them, CI runs them.
- Never commit `.mcp.json`. Commit messages end with `Co-Authored-By: Claude Opus 5.6 <noreply@anthropic.com>`.

## Review Focus

- The stream is deleted between two pages and a missing stream is allowed: the load must fail, not return an empty state (Task 5).
- An old event before the replay point can no longer be converted: the load works, because it's never converted (Task 5).
- The hot store has the replay point and the archive is down: the load works (Tasks 3 and 5).
- A custom reader ignores the start position and returns the same page again: an error, not an endless loop (Task 5).
- A stream was truncated and has no replay point left: the state is built from what's left, with the right version (Task 5).

## Files

| File | Responsibility |
|---|---|
| `src/Core/src/Eventuous.Persistence/Declarations/StateBuilder.cs` (new) | Collects the rules of a state |
| `src/Core/src/Eventuous.Persistence/Declarations/PersistenceCatalogBuilder.cs`, `PersistenceCatalog.cs` | New overloads, `ReplayFrom` in `StateProfile` |
| `src/Core/src/Eventuous.Persistence/Declarations/TypedPersistence.cs` | Backwards load, full load |
| `src/Core/src/Eventuous.Persistence/StateStore/StateStoreFunctions.cs` | `LoadFullHistory` |
| `src/Core/src/Eventuous.Persistence/EventStore/IEventReader.cs`, `TieredEventReader.cs` | Reader contract, lazy archive |
| `src/Testing/src/Eventuous.Testing/InMemoryEventStore.cs` | Backwards reads |
| `src/Testing/src/Eventuous.Testing/ReplayExtensions.cs` (new) | `EnsureSameReplay` |
| `KurrentDBEventStore.cs`, `RedisStore.cs`, `ElasticEventStore.cs` in their projects | Backwards reads |

---

### Task 1: In-memory backwards reads

**Files:**
- Modify: `src/Testing/src/Eventuous.Testing/InMemoryEventStore.cs` (`InMemoryStream.GetEventsBackwards`)
- Create: `src/Core/test/Eventuous.Tests/InMemoryEventStoreTests.cs`

**Interfaces:**
- Produces: `InMemoryEventStore.ReadEventsBackwards` works from `StreamReadPosition.End`, for any count, and after truncation.

- [ ] **Step 1: Write the failing tests.** Append five events with payloads 0-4 as `NewStreamEvent`, truncate at `truncateAt`, and compare revisions using `SequenceEqual`, because the order matters.

```csharp
[Test]
[Arguments(0, long.MaxValue, 3, new long[] { 4, 3, 2 })]
[Arguments(0, long.MaxValue, 100, new long[] { 4, 3, 2, 1, 0 })]
[Arguments(0, 2L, 2, new long[] { 2, 1 })]
[Arguments(2, long.MaxValue, 100, new long[] { 4, 3, 2 })]
[Arguments(2, 1L, 100, new long[0])]
[Arguments(5, long.MaxValue, 100, new long[0])]
public async Task ShouldReadBackwards(int truncateAt, long start, int count, long[] expected, CancellationToken cancellationToken)
```

- [ ] **Step 2: Run them.** Class filter `InMemoryEventStoreTests` in `src/Core/test/Eventuous.Tests`. Expected: all but `(0, 2, 2)` FAIL with `ArgumentOutOfRangeException`.
- [ ] **Step 3: Implement** `GetEventsBackwards`: take events with `Position <= from.Value` from the last one down, at most `count`.
- [ ] **Step 4: Run them again.** Expected: PASS. Run the whole `Eventuous.Tests` project. Expected: PASS.
- [ ] **Step 5: Commit** `fix(testing): read in-memory streams backwards from the end`.

### Task 2: Backwards reads in the real stores

**Files:**
- Modify: `src/Core/src/Eventuous.Persistence/EventStore/IEventReader.cs`
- Modify: `src/KurrentDB/src/Eventuous.KurrentDB/KurrentDBEventStore.cs:235`
- Modify: `src/Redis/src/Eventuous.Redis/RedisStore.cs:95`
- Modify: `src/Experimental/src/Eventuous.ElasticSearch/Store/ElasticEventStore.cs`
- Test: `src/Core/test/Eventuous.Tests.Persistence.Base/Store/Read.cs`, `Truncate.cs`
- Test: `src/KurrentDB/test/Eventuous.Tests.KurrentDB/Store/StreamingReadTests.cs`
- Test: `src/Redis/test/Eventuous.Tests.Redis/Store/Read.cs`

- [ ] **Step 1: Add shared tests**, which describe the contract and are expected to pass for SQL stores already.
  - `Read.cs`, `ShouldReadAllBackwardsFromEnd`: 10 events, read from `StreamReadPosition.End` with count 100, revisions are exactly 9 down to 0.
  - `Truncate.cs`, `ShouldReadTruncatedStreamBackwards`: 5 events truncated at 2; from `End` with count 100 the revisions are 4, 3, 2; from revision 1 the result is empty and nothing is thrown.
- [ ] **Step 2: Add the KurrentDB test** `ShouldReadSameEventsInBothDirectionsWithLinks` to `StreamingReadTests`: a stream with an ordinary event, a link and another ordinary event. Write the link with the client as `new EventData(Uuid.NewUuid(), "$>", "0@<other stream>"u8-encoded bytes, contentType: "application/octet-stream")`, pointing to an event in another stream. Forwards revisions are 0 and 2, and backwards revisions are 2 and 0.
- [ ] **Step 3: Add the Redis test** `ShouldNotSupportReadingBackwards`: `ReadEventsBackwards` throws `NotSupportedException` with a message that contains `backwards`.
- [ ] **Step 4: Run** the store test classes for Sqlite, Postgres, KurrentDB and Redis. Expected: the KurrentDB link test FAILS with an extra event, and the Redis test FAILS with `NotImplementedException`. If a shared test fails for a store, that's a real bug to fix in this task.
- [ ] **Step 5: Implement.**
  - KurrentDB: read backwards without `resolveLinkTos`.
  - Redis: `throw new NotSupportedException("Redis store cannot read streams backwards, so it cannot load states declared with replay rules")`.
  - Elasticsearch: `ReadEventsInternal` gets a `SortOrder` parameter and sorts by `StreamPosition` before `Take`. `ReadEvents` sorts ascending, `ReadEventsBackwards` descending. There's no test project for it, so it's only built. Say so in the PR description.
  - `IEventReader.ReadEventsBackwards` docs: the start is inclusive, and any position after the last event, such as `StreamReadPosition.End`, starts from the last one. Revisions go down. It returns `count` events unless the first available event is reached, and an empty sequence when reading an existing stream before that event.
- [ ] **Step 6: Run the same classes again.** Expected: PASS. Build the SQL Server tests and Elasticsearch. Expected: no errors or new warnings.
- [ ] **Step 7: Commit** `fix(persistence): make backwards reads consistent between stores`.

### Task 3: Read the archive only when needed

**Files:**
- Modify: `src/Core/src/Eventuous.Persistence/EventStore/TieredEventReader.cs` (`ReadEventsBackwards`)
- Test: `src/Core/test/Eventuous.Tests.Application/TieredEventStoreTests.cs`

**Interfaces:**
- Produces: `TieredEventReader.ReadEventsBackwards` returns all hot events of the page before it calls the archive.

- [ ] **Step 1: Write the failing test.** `FailingReader` needs a backwards read that fails in the same way as its forwards read.

```csharp
[Test]
public async Task Archive_is_not_read_before_hot_events_are_consumed() {
    // Hot store has revisions 3-5
    var failure = new IOException("Archive unavailable");
    var store   = new TieredEventStore(new ReadWindow(events[3..]), new FailingReader(failure));
    var read    = new List<long>();

    var thrown = await Should.ThrowAsync<IOException>(async () => {
            await foreach (var evt in store.ReadEventsBackwards(Stream, StreamReadPosition.End, 10, default)) read.Add(evt.Revision);
        }
    );

    thrown.ShouldBeSameAs(failure);
    read.ShouldBe(new long[] { 5, 4, 3 });
}
```

- [ ] **Step 2: Run it.** Expected: FAIL, `read` is empty.
- [ ] **Step 3: Implement.** Return the hot events first, then read the archive under the same conditions as now. `StreamNotFound` is still thrown only when both stores report a missing stream and nothing was returned.
- [ ] **Step 4: Run** `TieredEventStoreTests`, and the tiered store tests for Postgres and KurrentDB. Expected: PASS.
- [ ] **Step 5: Commit** `perf(persistence): read the archive only after the hot events`.

### Task 4: Declare replay points

**Files:**
- Create: `src/Core/src/Eventuous.Persistence/Declarations/StateBuilder.cs`
- Modify: `src/Core/src/Eventuous.Persistence/Declarations/PersistenceCatalogBuilder.cs`, `PersistenceCatalog.cs`
- Test: `src/Core/test/Eventuous.Tests/PersistenceCatalogTests.cs`

**Interfaces:**
- Produces:

```csharp
public sealed class StateBuilder<TState> where TState : State<TState>, new() {
    public StateBuilder<TState> ReplayFrom<TEvent>() where TEvent : class;
}

// StreamBuilder<TId>
public StreamBuilder<TId> For<TState>(Action<StateBuilder<TState>> configure) where TState : State<TState>, new();
// LogicalStoreBuilder
public LogicalStoreBuilder State<TState>(EventMap events, Action<StateBuilder<TState>> configure) where TState : State<TState>, new();

sealed record StateProfile(Type StateType, Type? IdType, FrozenSet<Type> ReplayFrom, EventMap Events);
```

- [ ] **Step 1: Write the failing tests** in `PersistenceCatalogTests`, using its `AssertRejected` and `Map`.
  - `ShouldKeepReplayPoints`: `For<AccountState>(s => s.ReplayFrom<PeriodOpened>().ReplayFrom<BalanceBroughtForward>())` and the same rules with `State<AccountState>(Map, ...)` give a profile with exactly these two types. `For<AccountState>()` gives an empty set.
  - `ShouldAllowRepeatedReplayPoint`: the same `ReplayFrom<PeriodOpened>()` twice gives one type.
  - `ShouldRejectReplayPointWithoutHandler`: `For<FraudDetectionState>(s => s.ReplayFrom<PeriodOpened>())` is rejected, and the message contains `FraudDetectionState` and `PeriodOpened`.
  - `ShouldRejectRulesAfterCatalogIsCreated`: keep the `StateBuilder<AccountState>` from the callback, create the catalog, call `ReplayFrom<PeriodOpened>()`. Expected: `PersistenceConfigurationException`.
- [ ] **Step 2: Run them.** Expected: build error, the overloads don't exist.
- [ ] **Step 3: Implement.** The builder checks `On<TEvent>` against the state's `GetRegisteredEventTypes()` when `ReplayFrom` is called. The check that a handled event is readable already exists in `EnsureCanHandle` and covers replay points too. The profile is created after the callback, and the existing methods pass no rules.
- [ ] **Step 4: Run** the whole `Eventuous.Tests` project. Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): declare replay points of a state`.

### Task 5: Load from the replay point

**Files:**
- Modify: `src/Core/src/Eventuous.Persistence/Declarations/TypedPersistence.cs`
- Test: `src/Core/test/Eventuous.Tests/ReplayFromTests.cs` (new; move `RecordingStore` out of `TypedPersistenceTests` into `Fixtures/RecordingStore.cs` to share it)
- Test: `src/Core/test/Eventuous.Tests.Application/DeclaredPersistenceTests.cs`

**Interfaces:**
- Consumes: `StateProfile.ReplayFrom` from Task 4, the backwards reads from Tasks 1 and 3.
- Produces: `readonly record struct LoadedEvents(ExpectedStreamVersion Version, bool FromReplayPoint, object[] Events)`. The signature of `TypedPersistence.Load` stays.

The algorithm, for a profile with a non-empty `ReplayFrom`:

```
position = End; previous = none; events = []
loop:
    received = 0
    for each evt in reader.ReadEventsBackwards(stream, position, PageSize):
        if previous != none and evt.Revision >= previous: throw InvalidOperationException
        if previous == none: version = evt.Revision
        previous = evt.Revision; received++
        events.add(convert(evt))                      // existing ToDomain, throws if there's no payload
        if converted type is in ReplayFrom: found; stop reading altogether
    if found or received == 0 or previous == 0: stop
    position = previous - 1
reverse events
```

`PageSize` is 500, as for forwards reads. `StreamNotFound` on the first page behaves as in the forwards load. On a later page it's wrapped in an `InvalidOperationException`, because the callers turn `StreamNotFound` into an empty state when a missing stream is allowed. No events at all gives `NoStream`, as today.

- [ ] **Step 1: Write the failing tests** in `ReplayFromTests`. The catalog has `For<AccountState>(s => s.ReplayFrom<PeriodOpened>())` and `For<FraudDetectionState>()` on `Account`. The seed is the one from `ShouldLoadDifferentStatesFromOneStream`: deposits of 10 and 15, `PeriodOpened(25)`, a deposit of 5.
  - `ShouldLoadFromReplayPoint`: with `LoadState` and `LoadAggregate`, by ID and by stream name: balance 30, version 3, and `Events`/`Original` are exactly `[PeriodOpened(25), Deposited(5)]`.
  - `ShouldReplayEverythingForOtherState`: `FraudDetectionState` has 3 deposits and version 3.
  - `ShouldUseNewestReplayPoint`: two `PeriodOpened` events, only the last one and what follows are loaded.
  - `ShouldFindReplayPointAroundPageBoundary`: `[Arguments(499, 1)] [Arguments(500, 2)] [Arguments(1000, 3)]` for the number of deposits of 1 after `PeriodOpened(25)`, and the expected `_raw.Reads`. The balance is 25 plus the deposits. Put a deposit of 100 before the replay point, so that a missed replay point is visible.
  - `ShouldReplayEverythingWithoutReplayPoint`: 501 deposits of 1, balance 501, version 500, 501 events in the original order.
  - `ShouldLoadWhenReplayPointIsOnlyOrLastEvent`.
  - `ShouldNotConvertEventsBeforeReplayPoint`: a `null` payload before `PeriodOpened` doesn't matter, one after it fails with the existing message.
  - `ShouldLoadTruncatedStream`: truncated in front of the last deposit, balance 5, version 3.
  - `ShouldFailWhenStreamDisappears`: a reader that throws `StreamNotFound` on the second page, with `failIfNotFound: false`. Expected: `InvalidOperationException`.
  - `ShouldFailWhenReaderRepeatsPage`: a reader that ignores the start position. Expected: `InvalidOperationException`.
  - `ShouldHandleMissingStream`: as the test with the same name in `TypedPersistenceTests`.
  - `ShouldNotNeedArchive`: a bound `TieredEventStore` whose hot store starts at revision 2 with `PeriodOpened(25)`, and an archive that throws. Expected: balance 30.
- [ ] **Step 2: Run them.** Expected: the tests for the shortened history, the archive, the disappearing stream and the repeated page FAIL. Those that describe full replay can pass already.
- [ ] **Step 3: Implement** the algorithm in `TypedPersistence`. States without rules keep the current code path with `FromReplayPoint` false.
- [ ] **Step 4: Run** `ReplayFromTests` and `TypedPersistenceTests`. Expected: PASS.
- [ ] **Step 5: Add the service test** `ShouldHandleCommandFromReplayPoint` to `DeclaredPersistenceTests` for both service types: a separate catalog with the same rule, the seed from above, and a deposit of 7. The result has balance 37 and one change. The new event is stored at revision 4 and nothing else is written. For the functional service, the handler gets exactly `[PeriodOpened(25), Deposited(5)]` as history. Check it by capturing the events in `ServiceOptions`.
- [ ] **Step 6: Run** the whole `Eventuous.Tests` and `Eventuous.Tests.Application` projects. Expected: PASS.
- [ ] **Step 7: Commit** `feat(persistence): load states from a replay point`.

### Task 6: Full history and the replay check

**Files:**
- Modify: `src/Core/src/Eventuous.Persistence/StateStore/StateStoreFunctions.cs`, `Declarations/TypedPersistence.cs`
- Create: `src/Testing/src/Eventuous.Testing/ReplayExtensions.cs`
- Test: `src/Core/test/Eventuous.Tests/ReplayFromTests.cs`

**Interfaces:**
- Consumes: `LoadedEvents.FromReplayPoint` from Task 5.
- Produces, as extensions of `IEventReader`:

```csharp
Task<FoldedEventStream<TState>> LoadFullHistory<TState>(StreamName streamName, bool failIfNotFound = true, CancellationToken cancellationToken = default);
Task<FoldedEventStream<TState>> LoadFullHistory<TState, TId>(TId id, bool failIfNotFound = true, CancellationToken cancellationToken = default);

// Eventuous.Testing
Task EnsureSameReplay<TState>(StreamName streamName, Action<TState, TState>? compare = null, CancellationToken cancellationToken = default);
```

`compare` gets the state from the full history first.

- [ ] **Step 1: Write the failing tests.**
  - `ShouldLoadFullHistory`: with the seed from Task 5, both overloads return all four events and version 3, and the one by ID sets the ID of a state that has one. An undeclared state on an unbound store loads by stream name as with `LoadState`.
  - `ShouldAcceptSameReplay`: the seed from Task 5 passes, since 10 + 15 = 25.
  - `ShouldReportDifferentReplay`: `PeriodOpened(20)` instead of 25. Expected: `ShouldAssertException`.
  - `ShouldReportReplayWithoutReplayPoint`: only deposits. Expected: `ShouldAssertException` with a message that contains `replay point`.
  - `ShouldUseCustomComparison`: `compare` gets balances 55 and 30 when the handler of a test state adds the opening amount to the balance.
- [ ] **Step 2: Run them.** Expected: build error, the methods don't exist.
- [ ] **Step 3: Implement.** `TypedPersistence` gets a load that ignores the rules and shares the code of the forwards path. `EnsureSameReplay` loads with the rules, fails if `FromReplayPoint` is false, loads the full history, compares the versions, and compares the states with `ShouldBeEquivalentTo` unless `compare` is given. The docs of `EnsureSameReplay` say that nothing may write to the stream meanwhile, and that private members are only covered by a custom comparison. Check that claim in `ShouldReportDifferentReplay` with a state that differs only in a private field, and adjust the docs to what Shouldly really does.
- [ ] **Step 4: Run** the whole `Eventuous.Tests` project. Expected: PASS.
- [ ] **Step 5: Commit** `feat(testing): compare a replay with the full history`.

### Task 7: Load through real stores and finish

**Files:**
- Create: `src/Core/test/Eventuous.Tests.Persistence.Base/Store/ReplayFrom.cs` (`StoreReplayTests<T>`)
- Modify: `StoreTests.cs` in the Sqlite, Postgres, SQL Server and KurrentDB test projects, one line each as for `StoreReadTests`
- Modify: XML docs of `LoadState`, `LoadAggregate`, `FoldedEventStream.Events` and `Aggregate.Original`

- [ ] **Step 1: Write the store test** `ShouldLoadFromReplayPoint`: bind the fixture's store to a catalog that uses the fixture's `TypeMapper`, store 501 deposits of 1, `PeriodOpened(25)` and a deposit of 5. Balance 30, version 502, two events, and `LoadFullHistory` returns 503 events with the same version. The deposits before `PeriodOpened` don't need to add up to 25 here.
- [ ] **Step 2: Run it** for Sqlite, Postgres and KurrentDB, build SQL Server. Expected: PASS.
- [ ] **Step 3: Document** that with replay rules, `Events` and `Original` start at the replay point, so domain logic must use the state to find out about older events.
- [ ] **Step 4: Check everything.** Build the solution. Run Core, Application, DependencyInjection, Subscriptions, Sqlite, Postgres, KurrentDB and Redis tests on net10.0 and net11.0, split into several runs. Run `rtk proxy dotnet format style Eventuous.slnx --verify-no-changes --severity warn`. Expected: all pass, no new warnings.
- [ ] **Step 5: Commit** `test(persistence): load from a replay point in all stores`.
