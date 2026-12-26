# Declarative Persistence, First Release: Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let an application declare stored event contracts and stream names once, and have both command styles and the direct typed extensions honor them with full replay.

**Architecture:** An immutable `EventMap` (Serialization) converts between stored and domain events. An immutable `PersistenceCatalog` (Persistence) holds one entry per logical store with its stream descriptions and state profiles. Stores carry a catalog binding through a wrapper. One internal resolver and one internal load/commit pair serve every typed entry point.

**Tech Stack:** C# preview, net8.0 to net11.0, TUnit, Roslyn analyzers, Microsoft.Extensions.DependencyInjection keyed services, Microsoft.Extensions.Hosting.Abstractions.

**Spec:** [2026-12-26-declarative-persistence-design.md](2026-12-26-declarative-persistence-design.md)

## Scope

This plan covers the design's "first implementation": explicit event names, stream names and upcasting with full replay. Each item below gets its own plan later:

1. `subscription.UseEventMap(...)` and moving the `EventHandler.On<T>` registration warning.
2. `ReplayFrom`, the same-stream snapshot reader, then generated snapshots and separate storage. The `state => ...` configuration overloads arrive here; this release ships `For<TState>()` and `AddPersistence<TState>(events)` without them.
3. `Ignore<T>()` and retention.

**Pull requests.** Tasks 1-2, 3-6, 7-8 and 9-10 each form one PR. Tasks 7-8 rewrite the registrations that open PR [#622](https://github.com/Eventuous/eventuous/pull/622) also rewrites, so #622 merges first.

## Global Constraints

- Targets `net11.0;net10.0;net9.0;net8.0`. `Eventuous.Serialization`, `Eventuous.Persistence`, `Eventuous.Application` and the DI package stay `IsAotCompatible`.
- Every `await` in library code ends with `.NoContext()`. Never use it in tests.
- Applications without declarations keep their type registrations, stream names, full replay and append behavior.
- No process-wide registry. Creating an `EventMap` has no global side effects.
- Reject blank prefixes and prefixes containing `-`.
- Resolution failures happen before any read or write.
- Public API carries XML docs. New files carry the repository's license header.
- Package versions go in `Directory.Packages.props` only.
- Run tests with `rtk proxy dotnet test --project <project> -f net10.0`; filter with `-- --treenode-filter "/*/*/<Class>/*"`.

## Decisions the spec leaves open

- **Exception types.** `PersistenceConfigurationException : InvalidOperationException` covers invalid declarations and unusable bindings. `EventMappingException : InvalidOperationException` covers a failed conversion.
- **Where failures surface in `Handle`.** Binding and mapping failures return `Result<TState>.FromError`. Missing endpoints keep throwing `ArgumentNullException`, as `ResolverNullCheckTests` pins.
- **State-only profiles count as coverage.** If one store declares `AddPersistence<TState>(events)`, every bound or unbound store selected for `TState` needs a profile. Otherwise a routed command could write unmapped events.
- **An undecodable event under a profile is an error.** A null payload throws and names the stream and revision.
- **Startup handler check rejects.** A state `On<T>` handler whose `T` is neither a map output nor a registered type fails catalog creation.

## Review Focus

- A custom naming function returning `default(StreamName)`: rejected before I/O (Task 4).
- An `AmendAppend` that drops or replaces an event under a profile: rejected, nothing written (Task 6).
- Two hosts in one process declaring the same map against `TypeMap.Instance`: the second starts normally (Task 7).
- A provider that is built but never started, as in tests and tools: resolving the store still builds and validates the catalog (Task 7).
- A stored event whose type is no longer registered: the load fails and names the revision instead of folding a gap (Task 5).

## File Structure

| File | Responsibility |
| --- | --- |
| `src/Core/src/Eventuous.Shared/TypeMap/TypeMapper.cs` | One name per type and one type per name |
| `src/Core/src/Eventuous.Serialization/EventMap/EventMap.cs` | Immutable conversions and wire registration |
| `src/Core/src/Eventuous.Serialization/EventMap/EventMapBuilder.cs` | `Map` and `Read` declarations with conflict checks |
| `src/Core/src/Eventuous.Serialization/EventMap/EventMappingException.cs` | Conversion failure |
| `src/Core/src/Eventuous.Persistence/Declarations/PersistenceCatalog.cs` | Frozen entries and coverage lookups |
| `src/Core/src/Eventuous.Persistence/Declarations/PersistenceCatalogBuilder.cs` | `PersistenceCatalogBuilder`, `LogicalStoreBuilder`, `StreamBuilder<TId>` |
| `src/Core/src/Eventuous.Persistence/Declarations/StreamDescription.cs` | Naming rule and state profiles for one ID type |
| `src/Core/src/Eventuous.Persistence/Declarations/BoundStores.cs` | Binding wrappers and `WithPersistence` |
| `src/Core/src/Eventuous.Persistence/Declarations/StreamResolver.cs` | The only place that picks a stream and profile |
| `src/Core/src/Eventuous.Persistence/Declarations/TypedPersistence.cs` | Load and commit |
| `src/Core/src/Eventuous.Persistence/Declarations/IPersistenceAware.cs` | Late binding for command services |
| `src/Extensions/src/Eventuous.Extensions.DependencyInjection/Registrations/Persistence.cs` | `AddPersistence`, endpoint recording, startup service |
| `test/Eventuous.Sut.Domain/Accounts.cs` | The design's banking example, shared by all tests |

---

### Task 1: One stored type per name

**Files:**
- Modify: `src/Core/src/Eventuous.Shared/TypeMap/TypeMapper.cs` (`AddType(Type, string?)`)
- Test: `src/Core/test/Eventuous.Tests/TypeRegistrationTests.cs`

**Interfaces:**
- Produces: `TypeMapper.AddType` throws `ArgumentException` when a different type owns the name, and leaves both lookups unchanged.

- [ ] **Step 1: Write the failing tests**

```csharp
[Test]
public async Task ShouldRejectNameOwnedByAnotherType() {
    var mapper = new TypeMapper();
    mapper.AddType<First>("same");
    await Assert.That(() => mapper.AddType<Second>("same")).Throws<ArgumentException>();
    await Assert.That(mapper.GetType("same")).IsEqualTo(typeof(First));
    await Assert.That(mapper.TryGetTypeName<Second>(out _)).IsFalse();
}

[Test]
public async Task ShouldAcceptRepeatedRegistration() {
    var mapper = new TypeMapper();
    mapper.AddType<Decorated>();
    mapper.AddType<Decorated>();
    mapper.AddType<Decorated>("decorated");
    await Assert.That(mapper.GetTypeName<Decorated>()).IsEqualTo("decorated");
}

record First;
record Second;
[EventType("decorated")] record Decorated;
```

Add `ShouldRejectBlankName`: `AddType<First>(" ")` throws `ArgumentException`.

- [ ] **Step 2: Run the tests.** Expected: all three FAIL. Today the second type overwrites the reverse entry, a repeated nameless call throws, and a blank name is accepted.
- [ ] **Step 3: Implement.** Compute `name ?? attribute?.EventType` first, then compare it with the registered name. A nameless repeat of a type registered explicitly without an attribute is also harmless. Check `_reverseMap` before writing either dictionary. Name both types in the message.
- [ ] **Step 4: Run every project that registers types:** `Eventuous.Tests`, `Eventuous.Tests.Application`, `Eventuous.Tests.Subscriptions`, `Eventuous.Tests.Extensions.AspNetCore`, `Eventuous.Tests.Sqlite`. Expected: PASS. `BookingPaymentRecorded` and `V1.RoomBooked` are each declared several times across samples and tests. If two such types meet in one process, rename the test-only one.
- [ ] **Step 5: Commit** `fix(shared): reject a type name already registered for another type`

### Task 2: Event map

**Files:**
- Create: the three `EventMap/` files, `test/Eventuous.Sut.Domain/Accounts.cs`
- Test: `src/Core/test/Eventuous.Tests/EventMapTests.cs`

**Interfaces:**
- Consumes: `TypeMapper.AddType` from Task 1.
- Produces, in namespace `Eventuous`:

```csharp
public sealed class EventMap {
    public static EventMap Create(Action<EventMapBuilder> configure);
    public object ToStored(object domainEvent);
    public object ToDomain(object storedEvent);
    public bool CanWrite(Type domainType);    // a writer exists
    public bool Produces(Type domainType);    // a reader yields this type
    public void RegisterTypes(ITypeMapper typeMapper);
}

public sealed class EventMapBuilder {
    public EventMapBuilder Map<T>(string name) where T : class;
    public EventMapBuilder Map<TDomain, TStored>(string name, Func<TDomain, TStored> toStored, Func<TStored, TDomain> toDomain) where TDomain : class where TStored : class;
    public EventMapBuilder Map<TDomain, TStored>(Func<TDomain, TStored> toStored, Func<TStored, TDomain> toDomain) where TDomain : class where TStored : class;
    public EventMapBuilder Read<TStored, TDomain>(string name, Func<TStored, TDomain> toDomain) where TStored : class where TDomain : class;
    public EventMapBuilder Read<TStored, TDomain>(Func<TStored, TDomain> toDomain) where TStored : class where TDomain : class;
}
```

`Accounts.cs` holds the design's `Money`, `AccountId`, events, states and stored contracts verbatim, in namespace `Eventuous.Sut.Domain.Accounts`, plus `static class AccountEventMap { public static EventMap Create(); }` with the design's five rules. Suppress EVTC001 in the file until Task 9 removes the need.

- [ ] **Step 1: Write the failing conversion tests** over `AccountEventMap.Create()`:

```csharp
await Assert.That(map.ToDomain(new DepositV1(1250))).IsEqualTo(new Deposited(new Money(12.50m)));
await Assert.That(map.ToDomain(new DepositV2(12.50m))).IsEqualTo(new Deposited(new Money(12.50m)));
await Assert.That(map.ToStored(new Deposited(new Money(12.50m)))).IsEqualTo(new DepositV2(12.50m));
await Assert.That(map.ToStored(new DayClosed())).IsEqualTo(new DayClosed());
await Assert.That(map.ToStored(passThrough)).IsSameReferenceAs(passThrough); // a type without a rule
```

- [ ] **Step 2: Write the failing rejection tests.** One test each. `Create` throws `ArgumentException` for: a blank name, one name on two stored types, two names on one stored type, two `Map<Deposited, _>` writers, `Map<_, DepositV2>` plus `Read<DepositV2, _>`. `Create` accepts `Map<DayClosed>("x")` twice. `ToStored` throws `EventMappingException` for a domain type that has only a `Read`, for a converter returning null, and for a converter that throws (original as `InnerException`).
- [ ] **Step 3: Write the failing registration tests.** `RegisterTypes` on a fresh `TypeMapper` resolves `"account.deposited.v2"` to `DepositV2` and leaves `Deposited` unregistered. Calling it twice, and with a second map repeating the same pair, succeeds. A second map giving the name to another type throws. A read-only `ITypeMapper` passes when both lookups agree and throws when either differs. A nameless rule passes when the stored type is attributed or already registered, and throws otherwise.
- [ ] **Step 4: Write the failing serializer test.** For both the default JSON serializer and `DefaultStaticEventSerializer` with a test `JsonSerializerContext`, sharing the registered mapper: `SerializeEvent(map.ToStored(new Deposited(new Money(12.50m)))).EventType` equals `"account.deposited.v2"`. A `{"cents":1250}` payload named `"account.deposited.v1"` deserializes and maps to `Deposited(Money(12.50))`.
- [ ] **Step 5: Run.** Expected: compilation FAILS on the missing `EventMap`.
- [ ] **Step 6: Implement.** Use one dictionary of writers keyed by exact domain type and one of readers keyed by exact stored type, both frozen on `Create`. Never chain conversions.
- [ ] **Step 7: Run `EventMapTests`.** Expected: PASS.
- [ ] **Step 8: Commit** `feat(serialization): add event maps with upcasting`

### Task 3: Persistence catalog

**Files:**
- Create: `PersistenceCatalog.cs`, `PersistenceCatalogBuilder.cs`, `StreamDescription.cs`, `PersistenceConfigurationException.cs` under `Declarations/`
- Modify: `src/Core/src/Eventuous.Domain/State.cs` (add `internal IReadOnlyCollection<Type> HandledEventTypes`), `src/Core/src/Eventuous.Persistence/StreamNameMap.cs` (add `internal bool HasMapping<TId>()`), `src/Core/src/Eventuous.Persistence/Eventuous.Persistence.csproj` (`InternalsVisibleTo` for `Eventuous.Extensions.DependencyInjection` and `Eventuous.Tests`)
- Test: `src/Core/test/Eventuous.Tests/PersistenceCatalogTests.cs`

**Interfaces:**
- Consumes: `EventMap` from Task 2.
- Produces:

```csharp
public sealed class PersistenceCatalog {
    public static PersistenceCatalog Create(Action<PersistenceCatalogBuilder> configure, ITypeMapper? typeMapper = null);
    internal StoreEntry? GetEntry(string? key);
    internal bool CoversState(Type stateType);
    internal bool CoversId(Type idType);
    internal void RejectLegacyMap(StreamNameMap map); // throws when it maps a declared ID type
}
public sealed class PersistenceCatalogBuilder { public LogicalStoreBuilder Store(string? key = null); }
public sealed class LogicalStoreBuilder {
    public LogicalStoreBuilder Stream<TId>(string prefix, EventMap events, Action<StreamBuilder<TId>> configure) where TId : Id;
    public LogicalStoreBuilder Stream<TId>(Func<TId, StreamName> getName, EventMap events, Action<StreamBuilder<TId>> configure) where TId : Id;
    public LogicalStoreBuilder State<TState>(EventMap events) where TState : State<TState>, new();
}
public sealed class StreamBuilder<TId> where TId : Id { public StreamBuilder<TId> For<TState>() where TState : State<TState>, new(); }
internal sealed record StateProfile(Type StateType, Type? IdType, EventMap Events);
```

`Store(key)` creates an empty entry when nothing follows, so a selectable store without declarations is still known to the catalog. A null `typeMapper` means `TypeMap.Instance`.

- [ ] **Step 1: Write the failing tests.** `Create` throws `PersistenceConfigurationException` for prefixes `""`, `" "` and `"Bank-Account"`; a second `Stream<AccountId>` in one store; a second profile for one state in one store, including one from `State<T>`; `For<TState>` on a `State<TState, OtherId>` inside `Stream<AccountId>`; and a state handling an event that is neither a map output nor registered. It accepts the same declarations under two keys with prefixes `"Account"` and `"Ledger"`. After `Create`, using a captured builder throws, and `CoversState`/`CoversId` report declarations from any entry. `RejectLegacyMap` throws for a map with `Register<AccountId>` and accepts an empty map and one registering another ID.
- [ ] **Step 2: Run.** Expected: compilation FAILS.
- [ ] **Step 3: Implement.** `Create` configures, calls `RegisterTypes` for every map, validates handled events, then freezes. `For<TState>` captures `new TState().HandledEventTypes` and finds a `State<,>` base through `Type.BaseType`, which is safe for AOT.
- [ ] **Step 4: Run `PersistenceCatalogTests`.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): add the persistence catalog`

### Task 4: Store binding and stream resolution

**Files:**
- Create: `BoundStores.cs`, `StreamResolver.cs` under `Declarations/`
- Test: `src/Core/test/Eventuous.Tests/StreamResolverTests.cs`

**Interfaces:**
- Consumes: Task 3 types.
- Produces:

```csharp
public static class PersistenceBindingExtensions {
    public static IEventStore  WithPersistence(this IEventStore store,   PersistenceCatalog catalog, string? key = null);
    public static IEventReader WithPersistence(this IEventReader reader, PersistenceCatalog catalog, string? key = null);
    public static IEventWriter WithPersistence(this IEventWriter writer, PersistenceCatalog catalog, string? key = null);
}
internal interface IPersistenceBound { PersistenceCatalog Catalog { get; } StoreEntry Entry { get; } }
internal readonly record struct PersistenceTarget(StreamName Stream, StateProfile? Profile);
internal static class StreamResolver {
    // Null when no endpoint is bound; throws when they carry different catalogs
    static PersistenceCatalog? GetCatalog(PersistenceCatalog? current, IEventReader? reader, IEventWriter? writer);
    static PersistenceTarget ForStream<TState>(PersistenceCatalog? catalog, IEventReader? reader, IEventWriter? writer, StreamName stream);
    static PersistenceTarget ForId<TState, TId>(PersistenceCatalog? catalog, IEventReader? reader, IEventWriter? writer, TId id, StreamNameMap? map, Func<StreamName> legacyName);
    static PersistenceTarget ForDeclaredId<TState, TId>(PersistenceCatalog? catalog, IEventReader? reader, IEventWriter? writer, TId id);
}
```

Resolution order, identical for all three methods:

1. No catalog: legacy name and no profile. `ForDeclaredId` throws.
2. The catalog covers neither the state nor, for ID methods, the ID type: same as 1.
3. Otherwise every supplied endpoint must be bound to one entry of that catalog.
4. ID methods: if the catalog covers the ID type, reject a `map` with a registration for it, require the entry's `Stream<TId>` and the state's profile inside it, and apply the naming rule.
5. ID methods, ID type uncovered: a state from a different ID's stream description throws. A state-only profile keeps the legacy name, except that `ForDeclaredId` throws.
6. `ForStream`: use the name verbatim and require the entry's profile for the state.

- [ ] **Step 1: Write the failing resolution tests.** Prefix gives `Account-42` and `Account-eu-42`; the function gives `accounts/42`; retail gives `Account-42` and business `Ledger-42`; `ForStream` keeps `Legacy-42` with the profile; a state-only profile keeps the legacy name; unrelated states and IDs stay legacy.
- [ ] **Step 2: Write the failing rejection tests.** Each throws `PersistenceConfigurationException`: an unbound reader; a reader and writer from different entries; different catalogs; a store entry lacking the declaration; `AccountLimitsState` by `AccountId`; a legacy map registering `AccountId`; `ForDeclaredId` without a catalog; a naming function returning `default(StreamName)`; `WithPersistence` with an unknown non-null key. Assert that rebinding a bound store to the same catalog and key succeeds and to another throws.
- [ ] **Step 3: Run.** Expected: compilation FAILS.
- [ ] **Step 4: Implement.** The wrappers forward every member, including the multi-stream `AppendEvents`, which would otherwise fall back to the non-atomic default. A null key on a catalog without a default entry binds to an empty entry.
- [ ] **Step 5: Run `StreamResolverTests`.** Expected: PASS.
- [ ] **Step 6: Commit** `feat(persistence): bind stores to a catalog and resolve streams`

### Task 5: Typed load and commit behind the direct extensions

**Files:**
- Create: `Declarations/TypedPersistence.cs`
- Modify: `AggregateStore/AggregatePersistenceExtensions.cs`, `StateStore/StateStoreFunctions.cs`, `StateStore/StateStore.cs` (delegate to `LoadState`)
- Test: `src/Core/test/Eventuous.Tests/TypedPersistenceTests.cs`

**Interfaces:**
- Consumes: `StreamResolver`, `PersistenceTarget`.
- Produces:

```csharp
internal readonly record struct LoadedEvents(ExpectedStreamVersion Version, object[] Events);
internal static class TypedPersistence {
    static Task<LoadedEvents> Load(IEventReader reader, PersistenceTarget target, bool failIfNotFound, CancellationToken cancellationToken);
    static Task<AppendEventsResult> Commit(
            IEventWriter                writer,
            PersistenceTarget           target,
            StreamName                  stream,          // after amendment
            ExpectedStreamVersion       expectedVersion,
            IReadOnlyCollection<object> facts,           // the domain events behind the final state
            NewStreamEvent[]            events,          // after amendment, same order
            CancellationToken           cancellationToken
        );
}
// New public overload
public Task<FoldedEventStream<TState>> LoadState<TState, TId>(TId id, bool failIfNotFound = true, CancellationToken cancellationToken = default);
```

- [ ] **Step 1: Write the failing tests** on `InMemoryEventStore`, through a counting wrapper that records reads and writes. The test aggregate is `BankAccount : Aggregate<AccountState>`.
  - Store a deposit of 10 through `StoreAggregate<BankAccount, AccountState, AccountId>`. The raw stream `Account-42` holds `DepositV2(10m)`. `LoadAggregate`, `LoadState` by ID and `LoadState` by name all give balance 10.
  - A raw stream of `DepositV1(1250)`, `DepositV2(5m)` loads as balance 17.50, revision 1, with `Original` and `Events` in domain types.
  - One stream read as `AccountState` and `FraudDetectionState`: deposits 10 and 15, `PeriodOpened(25)`, deposit 5 give balance 30, deposit count 3 and equal versions.
  - A null payload at revision 1 under a profile throws, and the message contains `Account-42` and `1`. Without a profile, `LoadAggregate` still skips it.
  - `amendEvent` changing metadata is stored. One replacing the payload throws and records zero writes.
  - `AccountLimitsState` works through `new StreamName("AccountLimits-42")` and through its own `AccountLimitsId`. Loading it by `AccountId` records zero reads.
  - `State<TState, TId>.Id` is set by the new overload.
- [ ] **Step 2: Run.** Expected: compilation FAILS.
- [ ] **Step 3: Implement.** Resolve before entering the existing `try` blocks so configuration errors aren't logged as load failures. With a profile, `Commit` requires `stream` to equal `target.Stream` and `events` to match `facts` in count, order and `Equals`, then replaces only `Payload`. Without one it appends unchanged. Keep the `WrongExpectedVersion` translation and the `NoOp` result for zero events. The public `Store(...)` functions stay raw.
- [ ] **Step 4: Run `Eventuous.Tests`, `Eventuous.Tests.Application` and `Eventuous.Tests.Sqlite`.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(persistence): apply persistence profiles in typed operations`

### Task 6: Command services

**Files:**
- Create: `Declarations/IPersistenceAware.cs`
- Modify: both `CommandService.cs`, both `CommandHandlerBuilder.cs`, `FunctionalService/HandlersMap.cs`, `FunctionalService/FuncServiceDelegates.cs`, `AggregateService/CommandHandlersMap.cs`, `Result.cs` (`Change.FromEvent`), `StateStoreFunctions.cs` (make `WithId` internal)
- Delete: the single-append `Store` in `Persistence/WriterExtensions.cs` once unused
- Test: `src/Core/test/Eventuous.Tests.Application/DeclaredPersistenceTests.cs`

**Interfaces:**
- Consumes: `StreamResolver`, `TypedPersistence`.
- Produces:

```csharp
public interface IPersistenceAware { void Bind(PersistenceCatalog catalog); }
// Both CommandService bases implement it explicitly and add:
protected void UsePersistence(PersistenceCatalog catalog);
// IDefineStreamName<TCommand, TState> adds:
ICommandHandlerBuilder<TCommand, TState> GetId<TId>(Func<TCommand, TId> getId) where TId : Id;
ICommandHandlerBuilder<TCommand, TState> GetIdAsync<TId>(Func<TCommand, CancellationToken, ValueTask<TId>> getId) where TId : Id;
// Internal handler shape, replacing the separate reader and writer resolvers:
delegate (IEventReader Reader, IEventWriter Writer) ResolveEndpointsFromCommand(object command);
```

- [ ] **Step 1: Write the failing behavior tests**, parameterized over an aggregate service on `BankAccount` and a functional service using `GetId`:
  - Both append `DepositV2` to `Account-42`, and each sees the other's deposits.
  - `Result.Changes` holds `Deposited` with `EventType` `"Deposited"`, although only `DepositV2` is registered. Assert that it's already materialized.
  - `ResolveStore` routes ID 42 to `Account-42` in retail and `Ledger-42` in business, and runs exactly once per command.
  - `GetIdAsync` behaves as `GetId`. A `State<TState, TId>` has its `Id` set, including for a new stream.
- [ ] **Step 2: Write the failing rejection tests.** Each returns an error result holding `PersistenceConfigurationException`, with zero reads and writes, for expected states `New`, `Existing` and `Any`: a store without the declaration; an unbound `TieredEventReader`; a writer from another entry; functional `GetId` without a catalog. An `AmendAppend` that removes an event, replaces one or changes the stream records zero writes. Changing metadata succeeds.
- [ ] **Step 3: Write the failing binding tests.** The constructor captures the catalog from a bound store. A resolver-only service works after `UsePersistence`. Binding the same catalog twice is harmless and a different one throws. Binding a service whose injected `StreamNameMap` registers `AccountId` throws. A service with no catalog and unbound stores keeps `BankAccount-42`.
- [ ] **Step 4: Run.** Expected: compilation FAILS.
- [ ] **Step 5: Implement.** Order in `Handle`:
  1. Get the ID or physical name, as today outside the `try`.
  2. Resolve both endpoints, also outside it, so a missing reader keeps throwing. This moves aggregate writer resolution ahead of the handler, as functional services already do.
  3. Inside the `try`: find the catalog, resolve the target once, load, act.
  4. Run `AmendAppend`, then handler and service `AmendEvent`, materialize `Changes`, and call `Commit`.

  The aggregate service passes its `StreamNameMap` to `ForId`. A catalog found only on a resolved store applies to that command and is never stored. `Change.FromEvent` looks the name up with `fail: false`.
- [ ] **Step 6: Run `Eventuous.Tests.Application` and `Eventuous.Tests.Extensions.AspNetCore`.** Expected: PASS, including `ResolverNullCheckTests`.
- [ ] **Step 7: Commit** `feat(app): resolve declared streams in command services`

### Task 7: Dependency injection for unkeyed stores

**Precondition:** #622 is merged and this branch contains it.

**Files:**
- Create: `Registrations/Persistence.cs`
- Modify: `Registrations/Stores.cs`, `StoreWithArchive.cs`, `Services.cs`, and the project file (`Microsoft.Extensions.Hosting.Abstractions`)
- Test: `src/Extensions/test/Eventuous.Tests.DependencyInjection/PersistenceRegistrationTests.cs` (reference `Eventuous.Sut.Domain` and `Eventuous.Testing`)

**Interfaces:**
- Consumes: Tasks 3-6.
- Produces:

```csharp
public LogicalStoreBuilder AddPersistence();
public IServiceCollection AddPersistence<TState>(EventMap events) where TState : State<TState>, new();
[Flags] internal enum StoreRoles { Reader = 1, Writer = 2 }
internal sealed class PersistenceRegistrations {
    static PersistenceRegistrations For(IServiceCollection services); // one instance per collection
    void AddEndpoint(string? key, StoreRoles roles);
    T Bind<T>(IServiceProvider provider, string? key, T endpoint) where T : class;
    PersistenceCatalog Build(IServiceProvider provider);
}
```

- [ ] **Step 1: Write the failing tests**, with tracing on and off:
  - The design's `AddPersistence().Stream<AccountId>("Account", ...)` example handles a command and a direct load by ID, whichever of `AddEventStore` and `AddPersistence` comes first.
  - `AddEventReaderWriter`, and a tiered reader with a hot writer, share one profile. A reader alone supports `LoadState`.
  - Both `AddCommandService` overloads bind the service, whether resolved as `T` or as `ICommandService<TState>`. Plain `AddSingleton` works through the constructor. A service with a store constructor and a reader/writer constructor still activates.
  - `PersistenceCatalog` is injectable.
  - Host start fails for: a writer added to `AddEventReaderWriter`; declarations without any endpoint; an injected `StreamNameMap` registering `AccountId`.
  - Resolving `IEventStore` from a provider that was never started fails the same way, and works for a valid setup.
  - Two hosts with the same declarations start in one process.
  - Without `AddPersistence`, `IEventStore` is still a `TracedEventStore` with tracing on, and duplicate roles are still allowed.
- [ ] **Step 2: Run.** Expected: compilation FAILS.
- [ ] **Step 3: Implement.** Every store registration records its roles before calling `TryAdd`, then wraps its outermost instance with `Bind`, which returns the endpoint untouched when nothing is declared. `Build` uses the registered `ITypeMapper` or `TypeMap.Instance`. `AddPersistence` registers the catalog as a singleton and an `IHostedLifecycleService` that resolves it in `StartingAsync`, so names are registered before any subscription starts. `AddCommandService<T, TState>()` creates `T` with `ActivatorUtilities.CreateInstance<T>` and calls `Bind` when the instance is `IPersistenceAware` and declarations exist.
- [ ] **Step 4: Run `Eventuous.Tests.DependencyInjection` and the Sqlite and Postgres `RegistrationTests`.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(di): add AddPersistence`

### Task 8: Keyed stores

**Files:**
- Modify: `Registrations/Stores.cs`, `StoreWithArchive.cs`, `Persistence.cs`
- Test: `src/Extensions/test/Eventuous.Tests.DependencyInjection/KeyedStoreTests.cs`

**Interfaces:**
- Consumes: `PersistenceRegistrations` from Task 7.
- Produces: `AddPersistence(string key)`, `AddPersistence<TState>(string key, EventMap events)`, and keyed forms of the type and factory overloads for all four registration methods and both archive overloads. Factory forms take the key first, as in the design: `AddEventReader<T>(string key, Func<IServiceProvider, T> getService)`. Type forms take `string key`.

- [ ] **Step 1: Write the failing tests.** Two keyed `InMemoryEventStore` registrations stay distinct instances; one command service routes ID 42 to `Account-42` and `Ledger-42`. `AddEventReader("retail", ...)` plus `AddEventWriter("retail", ...)` works in both orders. `AddPersistence("retial")` without endpoints fails at start and names the key. Removing the business declaration makes a command routed there fail with zero reads and writes. A key holding only a reader rejects a command and never borrows the default writer. The archive overloads bind under a key. Run with tracing on and off.
- [ ] **Step 2: Run.** Expected: compilation FAILS.
- [ ] **Step 3: Implement.** Register concrete types with `TryAddKeyedSingleton`, because two keys may share a provider type. Route the unkeyed and keyed overloads through one private helper that takes `string? key`.
- [ ] **Step 4: Run the project.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(di): add keyed event stores`

### Task 9: EVTC001 understands event maps

**Files:**
- Modify: `EventUsageAnalyzer.cs`, `WellKnownTypeNames.cs`, `AnalyzerReleases.Unshipped.md` in `src/Core/gen/Eventuous.Shared.Generators/`; remove the suppression from `test/Eventuous.Sut.Domain/Accounts.cs`
- Test: `src/Core/test/Eventuous.Tests.Shared.Analyzers/Analyzer_EventMap_Tests.cs`

**Interfaces:**
- Consumes: the `EventMapBuilder` method names from Task 2.
- Produces: `EVTC002` (warning), conflicting constant names within one `EventMap.Create` call. Global analyzer option `eventuous_defer_event_checks = true` turns off domain-usage checks for a project whose host declares persistence.

- [ ] **Step 1: Write the failing tests** with in-memory compilations. `AddType` in one file covers a usage in another. `Map<Deposited, DepositV2>` covers `Apply<Deposited>`, `State.On<Deposited>` and a functional `Act` returning `Deposited`. A lone `Read<DepositV1, Deposited>` covers `State.On` and still warns on `Apply` and `Act`. A subscription handler for `DepositV2` is covered by its `Map` or `Read`, and one for `Deposited` still warns. With the option set, domain usages are silent and subscription handlers still warn. Two constant names on one type, or one on two types, report EVTC002. Each diagnostic is reported once.
- [ ] **Step 2: Run.** Expected: FAIL; the existing 8 tests pass.
- [ ] **Step 3: Implement.** Collect registrations and candidate usages in concurrent collections during operation actions, and report from a compilation end action. This replaces the per-usage syntax tree walk. Compare method symbols, and add the new type names to `WellKnownTypeNames.All` so the pinning test covers them. The analyzer sees every map in the compilation and can't tell which one a host selects, so any matching map counts.
- [ ] **Step 4: Run the analyzer tests, then build with `rtk proxy dotnet build Eventuous.slnx -f net10.0`.** Expected: PASS and no new EVTC warnings. `rtk` hides analyzer warnings without `proxy`.
- [ ] **Step 5: Commit** `feat(analyzers): recognize event maps in EVTC001`

### Task 10: Migration warning, docs and full verification

**Files:**
- Modify: the analyzer files from Task 9, `src/Extensions/src/Eventuous.Extensions.DependencyInjection/README.md`
- Test: `src/Core/test/Eventuous.Tests.Shared.Analyzers/Analyzer_StreamHelper_Tests.cs`

**Interfaces:**
- Produces: `EVTC003` (warning), a call to `CommandService<TState>.GetStream(string)` when the compilation contains `StreamBuilder<TId>.For<TState>()` for the same state. The message says to use `.GetId(...)`.

- [ ] **Step 1: Write the failing tests.** The helper inside `.GetStream(cmd => GetStream(cmd.AccountId))` warns once when `For<AccountState>()` is in another file. `new StreamName("Legacy-42")`, a helper on another state and a compilation without a description don't warn.
- [ ] **Step 2: Run.** Expected: FAIL.
- [ ] **Step 3: Implement** in the compilation end action from Task 9.
- [ ] **Step 4: Document** `AddPersistence`, keyed stores and the `GetStream` to `GetId` migration in the README.
- [ ] **Step 5: Verify the solution.** Build `Eventuous.slnx` for all four target frameworks, then run the Core, Extensions, Gateway and Sqlite test projects on `net8.0` and `net11.0`. Expected: PASS. SQL Server tests don't run on macOS, so CI covers them.
- [ ] **Step 6: Commit** `feat(analyzers): warn on state-based stream names for declared streams`

After release, public API docs go to `eventuous-docs` and the new patterns to `eventuous-plugin`, as `CLAUDE.md` requires.
