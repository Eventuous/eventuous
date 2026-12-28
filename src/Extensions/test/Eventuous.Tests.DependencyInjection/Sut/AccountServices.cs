// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Eventuous.Tests.DependencyInjection.Sut;

public interface IMissingDependency;

public record Deposit(string AccountId, decimal Amount);

public abstract class AccountServiceBase : CommandService<AccountState> {
    protected AccountServiceBase(IEventReader reader, IEventWriter writer, string constructor) : base(reader, writer) {
        Constructor = constructor;

        On<Deposit>()
            .InState(ExpectedState.Any)
            .GetId(cmd => new AccountId(cmd.AccountId))
            .Act((_, _, cmd) => [new Deposited(new(cmd.Amount))]);
    }

    public string Constructor { get; }
}

public class AccountService(IEventReader reader, IEventWriter writer) : AccountServiceBase(reader, writer, "reader and writer");

/// <summary>
/// The container finds these constructors ambiguous when all the interfaces are registered.
/// </summary>
public class StoreOrReaderWriterService : AccountServiceBase {
    public StoreOrReaderWriterService(IEventStore  store) : base(store, store, "store") { }
    public StoreOrReaderWriterService(IEventReader reader, IEventWriter writer) : base(reader, writer, "reader and writer") { }
}

public class OptionalDependencyService(IEventStore store, IMissingDependency? missing = null) : AccountServiceBase(store, store, "optional") {
    public IMissingDependency? Missing { get; } = missing;
}

public class OverloadedService : AccountServiceBase {
    public OverloadedService(IEventStore store) : base(store, store, "store") { }
    public OverloadedService(IEventStore store, ITypeMapper        typeMapper) : base(store, store, "store and mapper") => _ = typeMapper;
    public OverloadedService(IEventStore store, IMissingDependency missing, ITypeMapper typeMapper) : base(store, store, "missing") => _ = (missing, typeMapper);
}

public class KeyedDependencyService([FromKeyedServices("audit")] IEventStore audit, IEventReader reader, IEventWriter writer)
    : AccountServiceBase(reader, writer, "keyed") {
    public IEventStore Audit { get; } = audit;
}

/// <summary>
/// Has no default store and resolves one that isn't bound, so only the registration can supply the catalog.
/// </summary>
public class ResolverOnlyService : CommandService<AccountState> {
    public ResolverOnlyService(InMemoryEventStore store) : base(null!)
        => On<Deposit>()
            .InState(ExpectedState.Any)
            .GetId(cmd => new AccountId(cmd.AccountId))
            .ResolveStore(_ => store)
            .Act((_, _, cmd) => [new Deposited(new(cmd.Amount))]);
}

public record RoutedDeposit(string Store, string AccountId, decimal Amount) : Deposit(AccountId, Amount);

/// <summary>
/// Selects one of two keyed stores per command.
/// </summary>
public class RoutingService : CommandService<AccountState> {
    public RoutingService([FromKeyedServices("retail")] IEventStore retail, [FromKeyedServices("business")] IEventStore business) : base(retail)
        => On<RoutedDeposit>()
            .InState(ExpectedState.Any)
            .GetId(cmd => new AccountId(cmd.AccountId))
            .ResolveStore(cmd => cmd.Store == "retail" ? retail : business)
            .Act((_, _, cmd) => [new Deposited(new(cmd.Amount))]);
}

public class KeyedReaderWriterService([FromKeyedServices("retail")] IEventReader reader, [FromKeyedServices("retail")] IEventWriter writer)
    : AccountServiceBase(reader, writer, "keyed reader and writer");

public class KeyedReaderDefaultWriterService([FromKeyedServices("retail")] IEventReader reader, IEventWriter writer)
    : AccountServiceBase(reader, writer, "keyed reader and default writer");

public class MissingDependencyService(IEventStore store, IMissingDependency missing) : AccountServiceBase(store, store, "missing") {
    // ReSharper disable once UnusedMember.Global
    public IMissingDependency Missing { get; } = missing;
}

/// <summary>
/// Custom service that doesn't use the base classes.
/// </summary>
public class CustomService : ICommandService<AccountState>, IPersistenceAware {
    public List<PersistenceCatalog> Catalogs { get; } = [];

    public void Bind(PersistenceCatalog catalog) => Catalogs.Add(catalog);

    public Task<Result<AccountState>> Handle<TCommand>(TCommand command, CancellationToken cancellationToken) where TCommand : class
        => Task.FromResult(Result<AccountState>.FromSuccess(new(), [], 0));
}
