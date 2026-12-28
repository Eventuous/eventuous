# Event Maps in Subscriptions Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let a subscription opt into event maps with `UseEventMap`, so its handlers get domain events instead of stored contracts.

**Architecture:** The subscription builder collects the maps in an `EventMapSet`. A filter placed directly before the consumer converts the message and passes on a wrapped context. `Subscribe` checks the stored names before it connects. While the builder creates handlers, the set is visible to `On<T>` on the same thread, so its warnings are right.

**Tech Stack:** .NET 10/11, C# preview, TUnit, Roslyn analyzers (netstandard2.0).

**Spec:** `docs/superpowers/specs/2026-12-28-subscription-event-maps-design.md`

## Global Constraints

- A subscription without `UseEventMap` behaves as it does today, including when warnings are given.
- `UseEventMap` never registers names or changes a type mapper.
- Every `await` in library code has `.NoContext()`; none in tests.
- Public members get XML docs. The code must stay AOT-compatible: no new reflection.
- New parameters go second from last. Multi-line lists end with a trailing comma where C# allows it.
- Don't change partitioned pipelines: the double async filter is separate work.
- Build with `rtk proxy dotnet build <project>`. Run tests with `rtk proxy dotnet test --project <dir> -f net10.0 -- --treenode-filter "/*/*/<Class>/*"`. Never use `--filter`, it runs no tests.
- Never commit `.mcp.json`. Commit messages end with `Co-Authored-By: Claude Opus 5.6 <noreply@anthropic.com>`.

## Review Focus

- A stored name is unknown to the serializer, so events would be skipped without a trace: starting must fail (Task 3).
- `UseEventMap` is called after `AddEventHandler`: the order must not matter (Tasks 2 and 4).
- A payload-less message, or one that no map knows, in a mapped subscription: handled as without a map (Task 2).
- A user adopts a map but keeps `On<DepositV1>`: a warning says it will never be called (Task 4).
- The gateway settles the message through the wrapped context: `GetContext<AsyncConsumeContext>()` finds the original (Task 6).

## Files

| File | Responsibility |
|---|---|
| `src/Core/src/Eventuous.Subscriptions/EventMaps/EventMapSet.cs` (new) | The maps of one subscription as one lookup, and the name check |
| `src/Core/src/Eventuous.Subscriptions/EventMaps/VisibleEventMaps.cs` (new) | Thread-scoped set for `On<T>` |
| `src/Core/src/Eventuous.Subscriptions/Filters/EventMapFilter.cs` (new) | Conversion and failure recording |
| `src/Core/src/Eventuous.Subscriptions/Context/MappedConsumeContext.cs` (new) | Context with the converted message |
| `Context/WrappedConsumeContext.cs`, `EventSubscription.cs`, `Registrations/SubscriptionBuilder.cs`, `Handlers/BaseEventHandler.cs`, `Handlers/EventHandler.cs`, `Diagnostics/SubscriptionsEventSource.cs` in the same project | Changed |
| `src/Core/src/Eventuous.Serialization/EventMap/EventMap.cs` and `.csproj` | Internal lookups, friend access for `Eventuous.Subscriptions` |
| `MongoProjector.cs`, `BlobStorageProjector.cs` | Use the shared check in `On<T>` |
| `EventUsageAnalyzer.cs`, `WellKnownTypeNames.cs` in `src/Core/gen/Eventuous.Shared.Generators` | `EVTC001` rule |

---

### Task 1: Several maps as one lookup

**Files:**
- Create: `src/Core/src/Eventuous.Subscriptions/EventMaps/EventMapSet.cs`
- Modify: `src/Core/src/Eventuous.Serialization/EventMap/EventMap.cs`, `src/Core/src/Eventuous.Serialization/Eventuous.Serialization.csproj` (`InternalsVisibleTo Include="Eventuous.Subscriptions"`)
- Test: `src/Core/test/Eventuous.Tests.Subscriptions/EventMapSetTests.cs`

**Interfaces:**
- Produces in `EventMap`: `internal IReadOnlyDictionary<Type, Reader> Readers { get; }` and `internal static bool IsRegistered(ITypeMapper typeMapper, Type storedType, string? name)`. The second is the condition now inside `Verify`, which then calls it.
- Produces `internal sealed class EventMapSet` in namespace `Eventuous.Subscriptions`:
  - `void Add(EventMap map)`
  - `object ToDomain(object stored)`
  - `bool Produces(Type type)`: some reader has it as its domain type, with or without a converter
  - `Type? GetConvertedType(Type storedType)`: the domain type if a reader with a converter reads `storedType`, otherwise null
  - `void VerifyNames(ITypeMapper typeMapper, string subscriptionId)`

- [ ] **Step 1: Write the failing tests** with records `V1(int A)`, `V2(int A)`, `D(int A)`, `Other(int A)`:

```csharp
ConvertsUsingAnyMap                 // maps V1->D and V2->Other: ToDomain(new V1(1)) == new D(1), ToDomain(new V2(2)) == new Other(2)
ReturnsUnknownMessageUnchanged      // same reference
DoesNotChainAcrossMaps              // maps V1->V2 and V2->D: ToDomain(new V1(1)) == new V2(1)
AcceptsTheSameMapTwice
AcceptsSharedRuleWithoutConverter   // Map<D>("d") in two maps
RejectsTwoReadersOfOneType          // V1->D and V1->Other: ArgumentException, message contains typeof(V1).FullName
RejectsConverterNextToUnchangedRule // Map<D>("d") and Read<D, D>("d", x => x)
RejectedMapLeavesTheSetUnchanged    // after the ArgumentException, the first map still converts and nothing of the second does
VerifyNamesAcceptsRegisteredNames   // after map.RegisterTypes(mapper) with a new TypeMapper
VerifyNamesRejectsMissingName       // InvalidOperationException, message contains the type, the subscription id and "RegisterTypes"
VerifyNamesRejectsAnotherName       // mapper has V1 as "old", the map says "v1"
VerifyNamesRejectsOneWayMapper      // ITypeMapper stub that resolves type -> name, but not name -> type
VerifyNamesRejectsNamelessUnknown   // Read<V1, D>(converter) without a name
VerifyNamesDoesNotChangeMapper      // after a failure, TryGetTypeName(typeof(V1)) is still false
```

- [ ] **Step 2: Run them.** `--treenode-filter "/*/*/EventMapSetTests/*"`. Expected: compilation fails, `EventMapSet` doesn't exist.
- [ ] **Step 3: Implement.** `Add` validates all readers of the map before it changes anything. `ToDomain` finds the one map that has a converter for the exact type and calls its `ToDomain`, so errors stay `EventMappingException`.
- [ ] **Step 4: Run again.** Expected: PASS. Also run `EventMapTests` in `src/Core/test/Eventuous.Tests`. Expected: PASS.
- [ ] **Step 5: Commit** `feat(subscriptions): combine event maps of a subscription`

### Task 2: Convert messages before the consumer

**Files:**
- Create: `Filters/EventMapFilter.cs`, `Context/MappedConsumeContext.cs`
- Modify: `Context/WrappedConsumeContext.cs` (`public virtual object? Message`), `Registrations/SubscriptionBuilder.cs`
- Test: `src/Core/test/Eventuous.Tests.Subscriptions/EventMapFilterTests.cs`, `src/Core/test/Eventuous.Tests.Subscriptions/SubscriptionEventMapTests.cs`

**Interfaces:**
- Consumes: `EventMapSet` from Task 1.
- Produces:
  - `internal sealed class MappedConsumeContext(IMessageConsumeContext innerContext, object message) : WrappedConsumeContext`, overriding `Message`
  - `internal sealed class EventMapFilter(EventMapSet maps) : ConsumeFilter<IMessageConsumeContext>` with `internal EventMapSet Maps { get; }`
  - `public SubscriptionBuilder UseEventMap(EventMap eventMap)` on the non-generic `SubscriptionBuilder`, which keeps `EventMapSet? _eventMaps`, null until the first call. It's visible to the derived builder as `private protected`.

- [ ] **Step 1: Write the failing tests.**

`EventMapFilterTests`, with a hand-made pipe:

```csharp
PassesConvertedMessage            // consumer sees D as IMessageConsumeContext.Message, and as WrappedConsumeContext.Message
KeepsOriginalContextData          // MessageType, MessageId, Metadata, Stream, all positions, Items and HandlingResults are the original's
PassesOriginalContextIfUnchanged  // no rule for the message: the same context instance reaches the consumer
ConversionFailureIsRecordedOnce   // converter throws: consumer not called, one Failure result, its exception is EventMappingException
KeepsAsyncContextReachable        // GetContext<AsyncConsumeContext>() on what the consumer gets returns the original instance
```

`SubscriptionEventMapTests`, through `AddSubscription` with a test subscription over `EventSubscription<T>` that exposes `Handler`, and one over `EventSubscriptionWithCheckpoint<T>` with `NoOpCheckpointStore` or an in-memory store:

```csharp
HandlerGetsDomainEventForAllVersions        // V1 and V2 payloads both reach On<D>
UnmappedSubscriptionGetsStoredContract      // the same payload in a second subscription without UseEventMap reaches On<V1>
UnmappedSubscriptionHasNoEventMapFilter     // Pipe.RegisteredFilters
OrderOfUseEventMapAndAddEventHandlerIsFree
CustomConsumerGetsDomainEvent               // UseConsumer
EarlierFilterAndPartitionKeyGetStoredContract // AddConsumeFilterFirst and WithPartitioning
PayloadlessMessageIsIgnored
FailureWithThrowOnErrorThrows               // direct: SubscriptionException, inner EventMappingException
FailureWithoutThrowOnErrorIsRecorded        // direct: no exception, handler not called
CheckpointStaysBeforeFailedEvent            // checkpointed, ThrowOnError = true: the run is dropped, the failed position isn't stored
CheckpointPassesFailedEvent                 // checkpointed, ThrowOnError = false: the next event is handled, its position is stored
PartitionTagIsKept                          // same partition tag on the consumer activity with and without a map
```

- [ ] **Step 2: Run them.** Expected: compilation fails, `UseEventMap` doesn't exist.
- [ ] **Step 3: Implement the filter.** It catches only `EventMappingException` from `ToDomain`, calls `context.Nack<EventMapFilter>(e)` on the context it received and returns. Exceptions of the next filter aren't caught. In `ResolveSubscription`, add it after `TracingFilter` and before `ConsumerFilter`, only if `_eventMaps` isn't null. The XML docs of `UseEventMap` say that names must be registered, that it can be called once per map, and that filters see stored contracts.
- [ ] **Step 4: Run both classes, then the whole `Eventuous.Tests.Subscriptions` project.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(subscriptions): convert stored contracts to domain events with UseEventMap`

### Task 3: Check the names when starting

**Files:**
- Modify: `src/Core/src/Eventuous.Subscriptions/EventSubscription.cs`
- Test: `src/Core/test/Eventuous.Tests.Subscriptions/SubscriptionEventMapTests.cs`

**Interfaces:**
- Consumes: `EventMapFilter.Maps`, `EventMapSet.VerifyNames`, `IUseTypeMapper` (internal in Serialization, visible since Task 1).

- [ ] **Step 1: Write the failing tests.** The test subscription counts calls of `Connect`.

```csharp
StartFailsWithoutNames          // InvalidOperationException naming the type; Connects == 0; IsRunning == false
StartsAfterNamesAreRegistered   // the same instance: fails, then RegisterTypes, then Subscribe succeeds
UsesMapperOfTheSerializer       // names only in the mapper of the keyed serializer: starts; only in TypeMap.Instance: fails
OpaqueSerializerIsNotChecked    // custom IEventSerializer without IUseTypeMapper: starts
UnmappedSubscriptionIsNotChecked
UnknownNameStaysIgnoredInUnmappedSubscription // mapped one has a serializer with its own mapper; the raw one ignores the event
```

- [ ] **Step 2: Run them.** Expected: `StartFailsWithoutNames` and the tests built on it FAIL, because the subscription starts.
- [ ] **Step 3: Implement.** Do the check as the first statement of the existing `try` in `Subscribe`, before `CreateRun`, so the existing `catch` retires the session.
- [ ] **Step 4: Run the class and `SupervisorTests`.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(subscriptions): don't start with unregistered names in event maps`

### Task 4: Warnings from `On<T>`

**Files:**
- Create: `src/Core/src/Eventuous.Subscriptions/EventMaps/VisibleEventMaps.cs`
- Modify: `Handlers/BaseEventHandler.cs`, `Handlers/EventHandler.cs`, `Diagnostics/SubscriptionsEventSource.cs`, `Registrations/SubscriptionBuilder.cs`, `MongoProjector.cs`, `BlobStorageProjector.cs`
- Test: `src/Core/test/Eventuous.Tests.Subscriptions/HandledTypeWarningTests.cs`, one test each in `Eventuous.Tests.Projections.MongoDB` and `Eventuous.Tests.Azure.Storage.Blobs`

**Interfaces:**
- Produces:
  - `internal static class VisibleEventMaps`: `[ThreadStatic]` current value, `static EventMapSet? Current { get; }`, `static Scope Use(EventMapSet? maps)`, where disposing `Scope` restores the previous value
  - `protected static void CheckHandledType<T>(ITypeMapper typeMapper) where T : class` on `BaseEventHandler`, with XML docs
  - event 3 in `SubscriptionsEventSource`, level Warning: `Handler for {0} will never be called, because an event map converts it to {1}`, with a `[NonEvent]` method `HandledTypeIsConverted(Type handled, Type converted)`

- [ ] **Step 1: Write the failing tests,** collecting events of `SubscriptionsEventSource.Log` with an `EventListener`. The listener is process-wide, so each test uses its own event types and looks only at those. Run the cases with composition, and with diagnostics on and off where the builder allows it.

```csharp
NoWarningForMappedDomainEvent        // On<D>, V1->D
WarnsAboutHandlerOfConvertedContract // On<V1>, V1->D: event 3 with both names, and no event 2
NoWarningIfAnotherReaderProducesIt   // V1->V2 and V2->D: On<V2>
WarnsAboutUnknownTypeInMappedSubscription // event 2
UnmappedSubscriptionWarnsAsBefore    // On<D> without a map: event 2 when the handler is constructed
NestedUnmappedSubscriptionHidesMaps  // a handler factory of a mapped subscription resolves an unmapped one, whose On<D> warns; the next handler of the outer one doesn't
ScopeIsRestoredAfterException        // VisibleEventMaps.Current is null after a handler factory throws
```

- [ ] **Step 2: Run them.** Expected: compilation fails, `VisibleEventMaps` doesn't exist.
- [ ] **Step 3: Implement.** `CheckHandledType<T>`: if the current set converts `T` and doesn't produce it, write event 3 and return; if the set produces `T`, return; otherwise do what `On<T>` does today. `ResolveHandlers` in the builder opens the scope with `_eventMaps`, also when it's null, and must finish creating the handlers inside it. Replace the three checks in `On<T>` with `CheckHandledType<T>(mapper)`.
- [ ] **Step 4: Run the class, the whole subscriptions test project, and the Mongo and Blob test projects** (these need Docker). Expected: PASS.
- [ ] **Step 5: Commit** `feat(subscriptions): make warnings about handled types aware of event maps`

### Task 5: `EVTC001` for handlers of mapped events

**Files:**
- Modify: `src/Core/gen/Eventuous.Shared.Generators/EventUsageAnalyzer.cs`, `src/Core/gen/Eventuous.Shared.Generators/WellKnownTypeNames.cs`
- Test: `src/Core/test/Eventuous.Tests.Shared.Analyzers/Analyzer_EventMap_Tests.cs`

**Interfaces:**
- Produces: `WellKnownTypeNames.SubscriptionBuilder = "Eventuous.Subscriptions.Registrations.SubscriptionBuilder"`, also in `All`, which an existing test resolves against the real assembly.

- [ ] **Step 1: Write the failing tests** using the existing `Domain`, `Handlers`, `Map(...)` and findings, and a source that calls `builder.UseEventMap(map)`:

```csharp
Should_cover_domain_handler_if_subscription_uses_map   // MapToV2 + UseEventMap: no findings
Should_cover_domain_handler_by_read                    // ReadV1 + UseEventMap: Apply, Act, StoredOn
Should_warn_domain_handler_if_map_does_not_produce_it  // UseEventMap with a map of another event: all findings
Should_not_defer_domain_handler                        // eventuous_defer_event_checks = true, no map in the project: DomainOn, StoredOn
```

`Should_cover_domain_event_and_stored_contract_by_map`, which has a map but no `UseEventMap`, must keep passing with `DomainOn`.

- [ ] **Step 2: Run them.** Expected: the first two FAIL with an extra `DomainOn`.
- [ ] **Step 3: Implement.** An invocation of `UseEventMap` on `SubscriptionBuilder` or a derived type sets a flag in `EventTypes`. With the flag set, `IsCovered` accepts `UsageKind.Subscription` if the type is in `_written` or `_read`. Mention `UseEventMap` in the description of `EVTC001`.
- [ ] **Step 4: Run the analyzer test project.** Expected: PASS.
- [ ] **Step 5: Commit** `feat(analyzers): accept handlers of domain events with UseEventMap`

### Task 6: Work together with `AddPersistence` and the gateway, and document it

**Files:**
- Modify: `src/Extensions/src/Eventuous.Extensions.DependencyInjection/README.md`
- Test: `src/Extensions/test/Eventuous.Tests.DependencyInjection/SubscriptionEventMapTests.cs`, `src/Gateway/test/Eventuous.Tests.Gateway/EventMapGatewayTests.cs`

- [ ] **Step 1: Write the tests.** These cover finished behavior, so they should pass at once. If one fails, fix the cause in the task that owns the code.

```csharp
// Host started with a TypeMapper of its own as ITypeMapper, and a serializer that uses it
NamesFromAddPersistenceAreEnough            // arguments: AddPersistence before and after AddSubscription
UnmappedSubscriptionIgnoresDeclaredMaps     // AddPersistence declares V1->D; without UseEventMap, On<V1> is called and On<D> isn't
// Gateway with awaitProduce = false, checkpointed subscription, a producer that holds its callbacks
MappedMessageIsNotAcknowledgedEarly
ProducerAckAcknowledgesOriginalContext      // the checkpoint advances after OnAck
ProducerNackFailsOriginalContext
OriginalMessageIsDomainEvent                // OriginalMessage is D, OriginalMessageType is the stored name
```

- [ ] **Step 2: Run them.** Expected: PASS.
- [ ] **Step 3: Write the README section** `## Use event maps in subscriptions`, after `### Command services`: the example from the spec, that it's optional, `RegisterTypes` for a process without `AddPersistence`, that filters and partition keys see stored contracts, and that a handler for a converted contract is never called. In `## Event maps in another project`, add how to turn off `EVTC001` in a projection project without the map.
- [ ] **Step 4: Check everything.**
  - `rtk proxy dotnet build Eventuous.slnx`: no errors, and no new warnings
  - `rtk proxy dotnet format style Eventuous.slnx --verify-no-changes --severity warn`: exit code 0
  - the test projects of Tasks 1–6 on net10.0 and net11.0: PASS
- [ ] **Step 5: Commit** `docs: describe event maps in subscriptions`
