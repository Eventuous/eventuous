# Event maps in subscriptions

Second part of the [declarative persistence design](../../plans/2026-12-26-declarative-persistence-design.md),
after the stores and command services in #646. Snapshots are designed separately.

## Why

Commands already work with domain events when a state has an event map. Projections still get the stored
contracts, so they must handle `DepositV1` and `DepositV2` where the domain has one `Deposited`. The persistence
rework blocks 1.0, so this part stays small and leaves the time for snapshots.

## Goals

* A subscription can use event maps, so its handlers get domain events for all stored versions.
* **It's optional.** A subscription without `UseEventMap` behaves as it does today, even if `AddPersistence`
  in the same application declares maps for the same events.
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

## Approaches

* **A. Convert right before the consumer (chosen).** One place for all providers and custom consumers, one
  conversion per event, and failures follow the subscription's policy. Custom filters see stored contracts.
* **B. Convert during deserialization.** Filters would see domain events. But without `ThrowOnError`, errors there
  are logged and the event is skipped, so a failed conversion would silently leave a projection wrong.
* **C. Convert around each handler.** Allows mapped and unmapped handlers together, but repeats conversions and
  makes it hard to tell what a handler gets.

## Behavior

**Conversion.** A filter in the consume pipe, after the tracing filter and directly before the consumer filter.
Tracing recognizes the async context by its type to record the partition, so the context must not be wrapped
before it. The filter is only added when the subscription has maps. It passes on a wrapped context that replaces
only `Message`. The message type, ID, metadata, positions, cancellation, handling results and acknowledgement
stay those of the original. `GetContext<AsyncConsumeContext>()` must keep working, as the gateway needs it.

**Failures.** A failed conversion is recorded the same way as a failed handler, and no handler is called. From there
the existing policy applies, with and without `ThrowOnError`.

**Several maps.** The maps act as one lookup by stored type, and the result is never converted again. `UseEventMap`
throws if a stored type is already read by another map, unless both leave it unchanged. Adding the same map
instance again has no effect.

**Names.** The stored names are registered with the type mapper of the serializer that the subscription uses,
before handlers are created and before the subscription starts. Named contracts of all the maps go first, as in the
persistence catalog. A conflicting name stops the host from starting.

**Warnings about unregistered types.** `EventHandler.On<T>`, `MongoProjector` and `BlobStorageProjector` warn when `T`
has no registered name. Domain events don't have one, so types that the subscription's maps produce must not cause
the warning. This is known only when the subscription is built, so the check moves there. Handlers used without
the builder keep their warning.

**A handler for a converted contract.** With a map that reads `DepositV1` as `Deposited`, `On<DepositV1>` can never be
called. This gets a warning at startup too.

**Analyzer.** `EVTC001` accepts `On<Deposited>` in an event handler when the project calls `UseEventMap` and one of its
maps produces `Deposited`. Without a `UseEventMap` call it still warns, because that handler would never be called.
The setting that defers domain checks to startup covers event handlers as well, for projections in a separate
project.

## Tests

* The same stream in a mapped and an unmapped subscription: domain events in one, stored contracts in the other,
  also when `AddPersistence` declares the map.
* Old and current versions reach the same handler; events without a rule pass through.
* The original message type, ID, metadata and positions are kept, and the checkpoint advances.
* A failing converter with and without `ThrowOnError`, for direct and async handling.
* Several maps, the same map twice, and conflicting maps.
* A process without `AddPersistence`, a custom serializer with its own type mapper, and conflicting names.
* Partition tags in traces, a custom consumer, and a gateway that doesn't await the producer.
* Warnings for the three handler types, and the analyzer with and without `UseEventMap`.

## Left to the implementer

The names of the filter and context types, how the wrapped context replaces `Message`, and how handlers expose
their event types for the startup check. The `Eventuous.Extensions.DependencyInjection` README gets a short section.
