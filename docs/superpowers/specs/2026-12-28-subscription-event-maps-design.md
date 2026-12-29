# Event maps in subscriptions

Second part of the [declarative persistence design](../../plans/2026-12-26-declarative-persistence-design.md),
after the stores and command services in #646. Snapshots are designed separately.

## Why

Commands already work with domain events when a state has an event map. Projections still get the stored
contracts, so they must handle `DepositV1` and `DepositV2` where the domain has one `Deposited`. The persistence
rework blocks 1.0, so this part stays small and leaves the time for snapshots.

## Goals

* A subscription can use event maps, so its handlers get domain events for all stored versions.
* **It's optional.** A subscription without `UseEventMap` behaves as it does today, even if another subscription
  or `AddPersistence` in the same application uses maps for the same events.
* A process that only runs projections can use a map without calling `AddPersistence`.

## Not included

* Taking maps from the persistence declarations automatically.
* Mapped and unmapped handlers in one subscription. Use two subscriptions.
* Splitting, merging or dropping events in a map. Snapshots, retention and ignored events.

## Usage

```csharp
services.AddSubscription<AllStreamSubscription, AllStreamSubscriptionOptions>(
    "Balances",
    builder => builder
        .UseEventMap(accountEvents)
        .UseEventMap(paymentEvents)
        .AddEventHandler<BalanceProjection>()
);
```

`BalanceProjection` uses `On<Deposited>`. An event that no map converts reaches the handlers unchanged.

`UseEventMap` only selects the conversions. The stored names must be registered, as for any subscription.
`AddPersistence` does that for its maps. A process without it registers them at startup:

```csharp
accountEvents.RegisterTypes(TypeMap.Instance);
paymentEvents.RegisterTypes(TypeMap.Instance);
```

A subscription whose serializer has its own type mapper needs the names in that mapper instead, also when
`AddPersistence` is used.

## Approaches

* **A. Convert right before the consumer (chosen).** One place for all providers and custom consumers, one
  conversion per event, and a failure is recorded as a handling failure. Custom filters see stored contracts.
* **B. Convert during deserialization.** Filters would see domain events. But without `ThrowOnError`, errors there
  turn into an empty message, which is recorded as ignored, so the failure isn't visible as one.
* **C. Convert around each handler.** Allows mapped and unmapped handlers together, but repeats conversions and
  makes it hard to tell what a handler gets.

## Behavior

**Conversion.** A filter in the consume pipe, directly before the consumer filter and after the tracing filter if there
is one. Tracing recognizes the async context by its type to record the partition, so the context must not be wrapped
before it. The filter is only added when the subscription has maps. It passes on a `WrappedConsumeContext` that
replaces only `Message`, also when it's read through `IMessageConsumeContext` or the base class. That property isn't
virtual today and becomes virtual. Everything else comes from the original context, and
`GetContext<AsyncConsumeContext>()` keeps working, as the gateway needs it.

Custom consumers and handlers get the domain event. Custom filters and the partition key function get the stored
contract. In a gateway with a map, `OriginalMessage` is the domain event and `OriginalMessageType` is still the stored
name.

**Failures.** The filter catches `EventMappingException` from the conversion, records it once with `Nack` on the
original context and returns without calling the consumer. It doesn't settle the message with the transport. From there
each provider does what it does for a failed handler today, which differs between providers. For subscriptions with a
checkpoint, `ThrowOnError` stops the run without moving the checkpoint past the event, and otherwise the event is
skipped.

**Several maps.** The maps act as one lookup by stored type, and the result is never converted again. `UseEventMap`
throws if another map already reads the same stored type, unless neither rule has a converter. `Read<T, T>` with a
converter counts as a conversion. Adding the same map instance again has no effect.

**Names.** `UseEventMap` registers nothing. The default type mapper is shared by the whole process, so registering a
name there could make another subscription start receiving events that it ignores today. A missing name would silently
skip events, so there is a check when a subscription with maps starts, before it connects. For each stored contract,
the type mapper of the serializer must give the name declared in the map, or any name if the map declares none, and
that name must lead back to the same type. `EventMap` already checks read-only mappers this way. The check never
changes the mapper. If it fails, starting fails with a message that names the type and suggests `RegisterTypes`. The
subscription isn't left running, and can be started again after the names are registered.

The check uses the serializer instance the subscription holds. It runs
after `AddPersistence` has registered its names, as that happens in an earlier phase of host startup. A custom
serializer that doesn't expose its mapper is not checked, and this is documented on `UseEventMap`.

**Warnings from `On<T>`.** `EventHandler`, `MongoProjector` and `BlobStorageProjector` warn in `On<T>` when `T` has no
registered name. While the builder creates the handlers of a subscription with maps, it makes these maps visible to
`On<T>` on the same thread, and restores the previous value afterwards, also after an exception. A subscription without
maps hides the ones of an outer subscription in the same way, as creating a handler can create another subscription.
With maps visible, `On<T>`:

* doesn't warn about an unregistered name if a map produces `T`;
* warns if a map converts `T` to another type and no map produces `T`, as the handler can never be called.

This covers wrapped and composed handlers. A handler instance gives its warnings once, for the subscription that
created it. So an instance created earlier may still warn about a mapped type, and one shared by a mapped and an
unmapped subscription may miss a warning for the other one. Only the log is affected. Otherwise nothing changes
without maps, including when the warning is given.

**Analyzer.** `EVTC001` accepts `On<Deposited>` in an event handler when the same project has a map that produces
`Deposited` and calls `UseEventMap`. This is an approximation, as it doesn't check that this subscription uses this
map. Checks for stored contracts stay the same, and so does `eventuous_defer_event_checks`, which doesn't cover event
handlers. A project that has projections of domain events but not the map gets the warning, and can turn off `EVTC001`
in its `.editorconfig`.

## Tests

* The same stream in a mapped and an unmapped subscription: domain events in one, stored contracts in the other,
  also when `AddPersistence` declares the map.
* An unmapped subscription still ignores an event with an unknown name when another subscription maps it, using a
  serializer with its own type mapper.
* Old and current versions reach the same handler; events without a rule pass through.
* A custom consumer and a typed handler get the same converted instance; an earlier filter and the partition key
  function get the stored contract. The message type, ID, metadata and positions are kept.
* A failing converter with and without `ThrowOnError`, for direct and async handling: one failure on the original
  context, no handler called, and the checkpoint stays or advances as described.
* Several maps, the same map twice, conflicting maps, shared rules without a converter, and `V1 -> V2` with `V2 -> D`.
* Startup without the names, with names from `AddPersistence` in both registration orders, with `RegisterTypes`, and
  with a serializer that has its own mapper. A mapper with another name for the type, and one that knows it in one
  direction only. After a failed start the subscription isn't running, didn't connect, and starts once the names are
  registered.
* A gateway that doesn't await the producer: no early acknowledgement, and both producer callbacks settle the original
  context.
* Partition tags in traces, compared with the same subscription without a map.
* Warnings for the three handler types, with composition and with tracing on and off, and for nested mapped and
  unmapped subscriptions, including a handler factory that throws.
* The analyzer with a map and `UseEventMap`, with a map only, and with handlers in a separate project.

## Left to the implementer

The names of the internal types, and how the projector packages get access to the visible maps. The
`Eventuous.Extensions.DependencyInjection` README gets a short section.

Partitioned subscriptions with a checkpoint have two async filters today, which can settle an event twice. That is a
separate fix.
