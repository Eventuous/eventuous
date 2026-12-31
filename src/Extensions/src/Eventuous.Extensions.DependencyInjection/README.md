# Eventuous ASP.NET Core

This package adds several DI extensions for `IServiceCollection`:

- `AddCommandService` to register app services
- `AddAggregateStore` to register the `AggregateStore` and a given `IEventStore` (Eventuous does not need aggregate store to be registered, only use it if you use the aggregate store in your application directly)
- `AddAggregate` to register aggregate types that require dependencies
- `AddEventStore`, `AddEventReaderWriter`, `AddEventReader` and `AddEventWriter` to register event stores, with or without a key
- `AddPersistence` to declare how events are stored and how streams are named

Keep in mind that we don't recommend having dependencies in aggregates, so you'd normally not need to use `AddAggregate`.

## Declare streams and event maps

An event map converts domain events to the contracts you store, and back. It has one current contract per domain event, and can read any number of old ones:

```csharp
// Domain
public readonly record struct Money(decimal Value);
public record AccountId(string Value) : Id(Value);
public record Deposited(Money Amount);

public record AccountState : State<AccountState> {
    public decimal Balance { get; init; }

    public AccountState() => On<Deposited>((state, e) => state with { Balance = state.Balance + e.Amount.Value });
}

// Stored contracts
public record DepositV1(long Cents);
public record DepositV2(decimal Amount);

public static class AccountEvents {
    public static readonly EventMap Map = EventMap.Create(m => {
        // Current contract, used to write and read
        m.Map<Deposited, DepositV2>(
            "account.deposited.v2",
            toStored: e => new(e.Amount.Value),
            toDomain: e => new(new Money(e.Amount))
        );
        // Old contract, only used to read
        m.Read<DepositV1, Deposited>("account.deposited.v1", e => new(new Money(e.Cents / 100m)));
    });
}
```

Declare the stream for the ID type, with its event map and the states loaded from it:

```csharp
services.AddEventStore<MyEventStore>();
services.AddCommandService<AccountService, AccountState>();

services.AddPersistence().Stream<AccountId>("Account", AccountEvents.Map, stream => stream.For<AccountState>());
```

The stream name for `AccountId("42")` is `Account-42`. The prefix can't be blank or contain a hyphen. For other names, use a function instead of the prefix, such as `id => new StreamName($"Bank-Account-{id.Value}")`.

To use an event map and keep the existing stream names, declare only the state:

```csharp
services.AddPersistence<AccountState>(AccountEvents.Map);
```

An event without a rule in the map is stored as is, so it still needs `[EventType]` or a registration in the type mapper.

### Validation

Declarations are checked when the host starts, before any hosted service starts, or earlier if a store is resolved before that. If something is wrong, you get one `PersistenceConfigurationException` with all the issues, both in its message and in its `Issues` property. The declaration calls only throw if the catalog is already created. The checks find:

- invalid stream prefixes, and states declared in the stream of another ID type;
- an ID type or a state that is declared twice in one store;
- invalid or incomplete rules for replay points and snapshots;
- stored type names that conflict with another map or the type mapper;
- states that handle unknown events;
- a `StreamNameMap` in the container with a rule for an ID type that has a stream declaration;
- an event serializer that uses another type mapper, with other names for the stored types. Only the default serializers are checked, either the one registered as `IEventSerializer` or `EventSerializer.Default`. A serializer that needs a scoped service is created in a temporary scope for this check;
- a direct registration, such as `AddSingleton<IEventStore>(...)` or the obsolete `AddAggregateStore`, that is made after one of these methods and overrides an interface of a declared store. It would ignore the declarations, so remove it;
- another `PersistenceCatalog` registered in the container;
- declarations added after building the service provider that uses them. This one is reported on its own.

The registration order doesn't matter, but only stores registered with `AddEventStore`, `AddEventReaderWriter`, `AddEventReader` and `AddEventWriter` use the declarations. An interface they don't supply, such as `AddSingleton<IEventStore>(...)` next to `AddEventReaderWriter`, isn't bound or checked. The host fails to start if a store has declarations, with or without a key, but no store, reader or writer is registered for it with one of these methods.

Registering an event store, reader or writer twice for the same key throws `InvalidOperationException` immediately, with or without declarations. So does a second function for a store type that is already registered. Use `AddEventReaderWriter` for one store. For two stores, use functions that return different types, such as `AddEventReader<IEventReader>(...)` and `AddEventWriter<IEventWriter>(...)`.

If the function for `AddEventReader` or `AddEventWriter` returns `IEventStore`, it only supplies that reader or writer. With declarations, getting `IEventStore` for the default store then throws, because the store can be a read-only replica. Use `AddEventStore` or `AddEventReaderWriter` when one store has both roles.

To replace a store in tests, remove its interfaces, then register the new store with the same methods:

```csharp
services.RemoveAll<IEventStore>().RemoveAll<IEventReader>().RemoveAll<IEventWriter>();
services.AddEventStore(_ => new InMemoryEventStore());
```

If the store type itself is already registered, such as with `AddEventStore<InMemoryEventStore>()`, remove it too before using a function for the same type.

### Command services

When there is at least one declaration, services registered with `AddCommandService<T, TState>()` are created by `ActivatorUtilities`:

- Their dependencies aren't checked when the service provider is built (`ValidateOnBuild`), so a missing dependency only fails when the service is resolved.
- Creating a service fails if it has two constructors with the same parameter types in a different order. Mark one of them with `[ActivatorUtilitiesConstructor]`.

## Use event maps in subscriptions

Event handlers get the stored contracts by default, also when persistence uses an event map. To handle domain events instead, add the map to the subscription:

```csharp
public class BalanceProjection : EventHandler {
    public BalanceProjection() => On<Deposited>(ctx => UpdateBalance(ctx.Stream.GetId(), ctx.Message.Amount));
}

services.AddSubscription<AllStreamSubscription, AllStreamSubscriptionOptions>(
    "Balances",
    builder => builder
        .UseEventMap(AccountEvents.Map)
        .AddEventHandler<BalanceProjection>()
);
```

`BalanceProjection` gets `Deposited` for both `DepositV1` and `DepositV2`. This is optional, and only affects subscriptions that call `UseEventMap`:

- Call it once per map to use several maps. Two maps can't read the same stored contract, unless neither of them converts it.
- An event that no map converts is handled unchanged.
- A handler for a contract that a map converts, such as `On<DepositV1>`, is never called, and writes a warning when it's created. Use another subscription to handle stored contracts.
- Custom consume filters and the partition key function get the stored contracts.
- A failed conversion is treated like a failed handler. In a subscription with a checkpoint, `ThrowOnError` decides if it stops at the event or skips it. Other subscriptions can redeliver the event, such as RabbitMQ by default.
- The failure is counted in `eventuous.subscription.errors.count` with `EventMapFilter` as the event handler.

The subscription doesn't start if its type mapper doesn't have the names of the stored contracts. `AddPersistence` registers them. An application without it, such as a separate projection service, does it before the host starts:

```csharp
AccountEvents.Map.RegisterTypes(TypeMap.Instance);
```

If the serializer of the subscription uses another type mapper, register the names there, also with `AddPersistence`. The check is skipped only for a custom serializer that doesn't implement `IUseTypeMapper`.

## Use several stores

Register each store with a key, and use the same key for its declarations:

```csharp
services.AddEventStore<RetailStore>("retail");
services.AddEventStore<BusinessStore>("business");

services.AddPersistence("retail").Stream<AccountId>("Account", AccountEvents.Map, stream => stream.For<AccountState>());
services.AddPersistence("business").Stream<AccountId>("Ledger", AccountEvents.Map, stream => stream.For<AccountState>());

services.AddCommandService<RoutingAccountService, AccountState>();
```

Select the store for each command with `ResolveStore`. Every store that a handler can select must declare the state:

```csharp
public record DepositTo(string Store, string AccountId, Money Amount);

public class RoutingAccountService : CommandService<AccountState> {
    public RoutingAccountService(
            [FromKeyedServices("retail")] IEventStore   retail,
            [FromKeyedServices("business")] IEventStore business
        ) : base(retail)
        => On<DepositTo>()
            .InState(ExpectedState.Any)
            .GetId(cmd => new AccountId(cmd.AccountId))
            .ResolveStore(cmd => cmd.Store == "business" ? business : retail)
            .Act((_, _, cmd) => [new Deposited(cmd.Amount)]);
}
```

One key can also have a separate reader and writer. They share the declarations of that key:

```csharp
services.AddEventReader<RetailReader>("retail");
services.AddEventWriter<RetailWriter>("retail");

services.AddPersistence("retail").Stream<AccountId>("Account", AccountEvents.Map, stream => stream.For<AccountState>());
```

Get them as `[FromKeyedServices("retail")] IEventReader` and `[FromKeyedServices("retail")] IEventWriter`. There is no `IEventStore` for such a key. A missing reader or writer is never taken from another store.

When there are declarations, a store can't be composed from the interfaces of another store, because they are already bound to the declarations of that store. For example, `AddEventStore(sp => new TieredEventStore(sp.GetRequiredKeyedService<IEventStore>("hot"), ...))` fails when the store is resolved. Compose it from the concrete types instead, such as `sp.GetRequiredKeyedService<HotStore>("hot")`.

## Move functional services from `GetStream` to `GetId`

The `GetStream(id)` helper of `CommandService<TState>` makes the stream name from the state type, and ignores the declared name. The analyzer reports it as `EVTC003` when the same project declares a stream for the state:

```csharp
public record Deposit(string AccountId, Money Amount);

public class AccountService : CommandService<AccountState> {
    public AccountService(IEventStore store) : base(store)
        => On<Deposit>()
            .InState(ExpectedState.Any)
            // Before: .GetStream(cmd => GetStream(cmd.AccountId))
            .GetId(cmd => new AccountId(cmd.AccountId))
            .Act((_, _, cmd) => [new Deposited(cmd.Amount)]);
}
```

- Check that the declared name is the same as before, otherwise the service won't find existing streams. For `AccountState`, the helper returns `Account-{id}`.
- If another project declares the stream, the analyzer can't see it. Look for calls to the helper yourself.
- `GetId` needs a stream declaration. Keep `GetStream` for states declared with `AddPersistence<TState>(events)`.
- To use a stream with another name on purpose, keep `.GetStream(...)` and create the name with `new StreamName(...)`.

## Event maps in another project

The analyzer warns about events without a registered name (`EVTC001`), but it can't see event maps declared in another project. If your domain project doesn't declare its own event maps, add a file named `.globalconfig` next to the project file:

```ini
is_global = true
eventuous_defer_event_checks = true
```

The analyzer then doesn't check events used by aggregates, states and command services in that project. The application checks the events handled by declared states when it starts. Events handled by subscriptions are still checked by the analyzer. The option has no effect in `.editorconfig`.

For the same reason, the analyzer warns about `On<Deposited>` in an event handler unless the project both declares a map that produces `Deposited` and calls `UseEventMap`. If a project has only the handlers, turn the check off in its `.editorconfig`:

```ini
[*.cs]
dotnet_diagnostic.EVTC001.severity = none
```
