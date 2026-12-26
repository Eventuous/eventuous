// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Diagnostics.Tracing;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;
using Eventuous.Tests.DependencyInjection.Sut;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Eventuous.Tests.DependencyInjection;

// Diagnostics is process-wide. No other tests may observe the temporary setting.
[NotInParallel]
public class KeyedStoreTests {
    const string Retail   = "retail";
    const string Business = "business";

    static readonly AccountId  Id     = new("42");
    static readonly StreamName Stream = new("Account-42");
    static readonly StreamName Ledger = new("Ledger-42");

    // Declarations

    [Test]
    [MatrixDataSource]
    public async Task OneServiceUsesTheStreamNamesOfEachStore(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool factory,
            [Matrix(true, false)] bool declareFirst
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => {
                if (declareFirst) Declare(services);

                if (factory) {
                    services.AddEventStore(Retail, _ => new InMemoryEventStore());
                    services.AddEventStore(Business, _ => new InMemoryEventStore());
                }
                else {
                    services.AddEventStore<InMemoryEventStore>(key: "retail");
                    services.AddEventStore<InMemoryEventStore>(key: "business");
                }

                services.AddCommandService<RoutingService, AccountState>();
                if (!declareFirst) Declare(services);
            }
        );
        await host.StartAsync();

        var service = host.Services.GetRequiredService<ICommandService<AccountState>>();
        (await service.Handle(new RoutedDeposit(Retail, Id, 10), default)).ThrowIfError();
        (await service.Handle(new RoutedDeposit(Business, Id, 20), default)).ThrowIfError();

        var retail   = host.Services.GetRequiredKeyedService<InMemoryEventStore>(Retail);
        var business = host.Services.GetRequiredKeyedService<InMemoryEventStore>(Business);
        business.ShouldNotBeSameAs(retail);
        (await ReadPayloads(retail, Stream)).ShouldBe([new DepositV2(10)]);
        (await ReadPayloads(business, Ledger)).ShouldBe([new DepositV2(20)]);
        (await retail.StreamExists(Ledger, default)).ShouldBeFalse();
        (await business.StreamExists(Stream, default)).ShouldBeFalse();
        (await LoadBalance(host.Services.GetRequiredKeyedService<IEventStore>(Retail))).ShouldBe(10);
        (await LoadBalance(host.Services.GetRequiredKeyedService<IEventStore>(Business))).ShouldBe(20);
        await host.StopAsync();

        static void Declare(IServiceCollection services) {
            DeclareAccounts(services, Retail);
            DeclareAccounts(services, Business, "Ledger");
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task SeparateReaderAndWriterShareTheDeclaration(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool readerFirst,
            [Matrix(true, false)] bool declareFirst
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var (hot, archive)    = await CreateTiers();
        var services          = new ServiceCollection().AddCommandService<KeyedReaderWriterService, AccountState>();

        if (declareFirst) DeclareAccounts(services, Retail);
        if (readerFirst) services.AddEventReader("retail", _ => new TieredEventReader(hot, archive));
        services.AddEventWriter("retail", _ => hot);
        if (!readerFirst) services.AddEventReader("retail", _ => new TieredEventReader(hot, archive));
        if (!declareFirst) DeclareAccounts(services, Retail);
        await using var provider = Build(services);

        await DepositOk(provider, 7);

        (await ReadPayloads(hot, Stream)).ShouldBe([new DepositV2(7)]);
        (await LoadBalance(provider.GetRequiredKeyedService<IEventReader>(Retail))).ShouldBe(19.5m);
        provider.GetKeyedService<IEventStore>(Retail).ShouldBeNull();
    }

    [Test]
    [MatrixDataSource]
    public async Task ReaderWriterUsesTheDeclaration([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool factory) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = DeclareAccounts(new ServiceCollection().AddCommandService<KeyedReaderWriterService, AccountState>(), Retail);
        Register<InMemoryEventStore>(services, Retail, Registration.ReaderWriter, factory, _ => new());
        await using var provider = Build(services);

        await DepositOk(provider, 7);

        (await ReadPayloads(provider.GetRequiredKeyedService<InMemoryEventStore>(Retail), Stream)).ShouldBe([new DepositV2(7)]);
        provider.GetKeyedService<IEventStore>(Retail).ShouldBeNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ArchiveStoreFactoriesUseTheDeclaration(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var (hot, archive)    = await CreateTiers();

        var services = new ServiceCollection()
            .AddEventStore(Retail, _ => hot, _ => archive)
            .AddCommandService<KeyedReaderWriterService, AccountState>();
        await using var provider = Build(DeclareAccounts(services, Retail));

        await DepositOk(provider, 7);

        (await ReadPayloads(hot, Stream)).ShouldBe([new DepositV2(7)]);
        (await LoadBalance(provider.GetRequiredKeyedService<IEventStore>(Retail))).ShouldBe(19.5m);
        provider.GetService<IEventStore>().ShouldBeNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ArchiveStoreTypesUseTheDeclarationOfTheirKey(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        var services = new ServiceCollection()
            .AddEventStore<InMemoryEventStore, DisposableStore>(Retail)
            .AddEventStore<InMemoryEventStore, DisposableStore>(Business);
        DeclareAccounts(services, Retail);
        await using var provider = Build(DeclareAccounts(services, Business, "Ledger"));

        await Append(provider.GetRequiredKeyedService<DisposableStore>(Retail), Stream, new DepositV1(1250));
        await Append(provider.GetRequiredKeyedService<InMemoryEventStore>(Business), Ledger, new DepositV2(3));

        (await LoadBalance(provider.GetRequiredKeyedService<IEventStore>(Retail))).ShouldBe(12.5m);
        (await LoadBalance(provider.GetRequiredKeyedService<IEventReader>(Business))).ShouldBe(3);
        provider.GetService<IEventStore>().ShouldBeNull();
        provider.GetService<InMemoryEventStore>().ShouldBeNull();
        provider.GetService<DisposableStore>().ShouldBeNull();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StateDeclarationKeepsTheStreamName(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();
        await Append(raw, Stream, new DepositV1(1250));

        var services = new ServiceCollection().AddEventStore(Retail, _ => raw).AddPersistence<AccountState>(Retail, AccountEventMap.Create());
        await using var provider = Build(services);

        (await provider.GetRequiredKeyedService<IEventStore>(Retail).LoadState<AccountState>(Stream)).State.Balance.ShouldBe(new(12.5m));
    }

    // Factories that return a store interface

    [Test]
    [MatrixDataSource]
    public async Task InterfaceFactorySuppliesBoundEndpoints(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool declareFirst,
            [Matrix] InterfaceFactory  registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        using var traces      = new TraceCounter();
        var       raw         = new DisposableStore();
        var       services    = new ServiceCollection();
        if (declareFirst) DeclareAccounts(services, Retail);
        services.AddInterfaceFactory(registration, Retail, _ => raw);
        if (!declareFirst) DeclareAccounts(services, Retail);
        await using var provider = Build(services);
        var catalog    = provider.GetRequiredService<PersistenceCatalog>();
        var interfaces = registration.GetInterfaces();

        foreach (var type in new[] { typeof(IEventStore), typeof(IEventReader), typeof(IEventWriter) }) {
            (provider.GetKeyedService(type, Retail) != null).ShouldBe(interfaces.Contains(type), type.Name);
            provider.GetKeyedServices(type, KeyedService.AnyKey).ShouldNotContain(raw);
        }

        // Binding returns the same instance only when it's already bound to the same store
        if (provider.GetKeyedService<IEventStore>(Retail) is { } store) store.WithPersistence(catalog, Retail).ShouldBeSameAs(store);

        if (provider.GetKeyedService<IEventWriter>(Retail) is { } writer) {
            writer.WithPersistence(catalog, Retail).ShouldBeSameAs(writer);
            await Append(writer, Stream, new DepositV2(5));
            traces.Take().ShouldBe(tracing ? 1 : 0);
        }
        else {
            await Append(raw, Stream, new DepositV2(5));
        }

        (await ReadPayloads(raw, Stream)).ShouldBe([new DepositV2(5)]);

        if (provider.GetKeyedService<IEventReader>(Retail) is { } reader) {
            reader.WithPersistence(catalog, Retail).ShouldBeSameAs(reader);
            traces.Take();
            await ReadPayloads(reader, Stream);
            traces.Take().ShouldBe(tracing ? 1 : 0);
            (await LoadBalance(reader)).ShouldBe(5);
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CommandUsesTheStoreFromInterfaceFactory(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       retail      = new InMemoryEventStore();
        var       business    = new InMemoryEventStore();

        var services = new ServiceCollection()
            .AddEventStore<IEventStore>(Retail, _ => retail)
            .AddEventStore<IEventStore>(Business, _ => business)
            .AddCommandService<RoutingService, AccountState>();
        DeclareAccounts(services, Retail);
        DeclareAccounts(services, Business, "Ledger");
        await using var provider = Build(services);
        var service = provider.GetRequiredService<ICommandService<AccountState>>();

        (await service.Handle(new RoutedDeposit(Retail, Id, 10), default)).ThrowIfError();
        (await service.Handle(new RoutedDeposit(Business, Id, 20), default)).ThrowIfError();

        (await ReadPayloads(retail, Stream)).ShouldBe([new DepositV2(10)]);
        (await ReadPayloads(business, Ledger)).ShouldBe([new DepositV2(20)]);
    }

    [Test]
    [MatrixDataSource]
    public async Task InterfaceFactoriesOfOneKeyKeepTheirStores(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool readerFirst,
            [Matrix(true, false)] bool declare
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       replica     = new InMemoryEventStore();
        var       primary     = new InMemoryEventStore();
        await Append(replica, Stream, new DepositV2(1));
        var services = new ServiceCollection();
        if (readerFirst) services.AddEventReader<IEventStore>(Retail, _ => replica);
        services.AddEventWriter<IEventStore>(Retail, _ => primary);
        if (!readerFirst) services.AddEventReader<IEventStore>(Retail, _ => replica);
        if (declare) DeclareAccounts(services, Retail);
        await using var provider = Build(services);

        await Append(provider.GetRequiredKeyedService<IEventWriter>(Retail), Stream, new DepositV2(2));

        (await ReadPayloads(provider.GetRequiredKeyedService<IEventReader>(Retail), Stream)).ShouldBe([new DepositV2(1)]);
        (await ReadPayloads(primary, Stream)).ShouldBe([new DepositV2(2)]);
        provider.GetKeyedService<IEventStore>(Retail).ShouldBeNull();
    }

    [Test]
    [MatrixDataSource]
    public async Task StoreFromInterfaceFactoryIsDisposedOnce(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool asyncDisposal,
            [Matrix(true, false)] bool declare,
            [Matrix] InterfaceFactory  registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        List<ICountDisposals> stores   = [];
        var                   services = new ServiceCollection().AddInterfaceFactory(registration, Retail, _ => Create());
        if (declare) DeclareAccounts(services, Retail);

        await using (var provider = Build(services)) {
            ResolveAll(provider, Retail);
            ResolveAll(provider, Retail);
        }

        stores.ShouldHaveSingleItem().Disposals.ShouldBe(1);

        IEventStore Create() {
            InMemoryEventStore store = asyncDisposal ? new AsyncDisposableStore() : new DisposableStore();
            stores.Add((ICountDisposals)store);

            return store;
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task StoreSharedByInterfaceFactoriesIsDisposedOnce([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool asyncDisposal) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        InMemoryEventStore shared   = asyncDisposal ? new AsyncDisposableStore() : new DisposableStore();
        var                services = new ServiceCollection()
            .AddEventReader<IEventReader>(Retail, _ => shared)
            .AddEventWriter<IEventStore>(Retail, _ => shared)
            .AddEventStore<IEventStore>(Business, _ => shared);

        await using (var provider = Build(services)) {
            ResolveAll(provider, Retail);
            ResolveAll(provider, Business);
            await Append(provider.GetRequiredKeyedService<IEventWriter>(Business), Stream, "shared");
            (await ReadPayloads(provider.GetRequiredKeyedService<IEventReader>(Retail), Stream)).ShouldBe(["shared"]);
        }

        ((ICountDisposals)shared).Disposals.ShouldBe(1);
    }

    [Test]
    [MatrixDataSource]
    public async Task ExistingInterfacesArePreservedByInterfaceFactory([Matrix(true, false)] bool tracing, [Matrix] InterfaceFactory registration) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       existing    = new InMemoryEventStore();
        IServiceCollection services = new ServiceCollection();
        foreach (var type in registration.GetInterfaces()) services.Add(new(type, Retail, existing));

        services.AddInterfaceFactory(registration, Retail, _ => throw new InvalidOperationException());
        await using var provider = Build(services);

        foreach (var type in registration.GetInterfaces()) provider.GetRequiredKeyedService(type, Retail).ShouldBeSameAs(existing);
    }

    [Test]
    public void InterfaceFactoryRejectsNonSingletonInterface() {
        var services = new ServiceCollection().AddKeyedScoped<IEventStore, InMemoryEventStore>(Retail);

        var exception = Should.Throw<InvalidOperationException>(() => services.AddEventReader<IEventStore>(Retail, _ => new InMemoryEventStore()));

        exception.Message.ShouldContain($"{typeof(IEventStore)} is already registered as scoped with key 'retail'");
        services.Count.ShouldBe(1);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DuplicateRolesOfInterfaceFactoriesAreRejected(bool tracing) {
        using var diagnostics    = new DiagnosticsSetting(tracing);
        await using var provider = Build(
            DeclareAccounts(new ServiceCollection(), Retail)
                .AddEventReaderWriter<IEventStore>(Retail, _ => new InMemoryEventStore())
                .AddEventWriter<IEventWriter>(Retail, _ => new InMemoryEventStore())
        );

        Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<PersistenceCatalog>())
            .Message.ShouldContain("Event writer is registered more than once for store 'retail'");
    }

    // Rejected setup

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UnknownKeyIsRejectedAtStart(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        using var host        = CreateHost(services => DeclareAccounts(services.AddEventStore<InMemoryEventStore>(Retail), "retial"));

        var exception = await Should.ThrowAsync<PersistenceConfigurationException>(() => host.StartAsync());

        exception.Message.ShouldContain("No event store, reader or writer is registered for store 'retial'");
        exception.Message.ShouldContain("with the same key");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DuplicateRoleOfOneKeyIsRejected(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => DeclareAccounts(
                services.AddEventReaderWriter<InMemoryEventStore>(Retail).AddEventWriter<DisposableStore>(Retail),
                Retail
            )
        );

        var exception = await Should.ThrowAsync<PersistenceConfigurationException>(() => host.StartAsync());

        exception.Message.ShouldContain("Event writer is registered more than once for store 'retail'");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task SecondFactoryOfTheSameTypeAndKeyIsRejected(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => DeclareAccounts(
                services.AddEventReader(Retail, _ => new InMemoryEventStore()).AddEventWriter(Retail, _ => new InMemoryEventStore()),
                Retail
            )
        );

        var exception = await Should.ThrowAsync<PersistenceConfigurationException>(() => host.StartAsync());

        exception.Message.ShouldContain("creates the event writer of store 'retail' has no effect");
    }

    [Test]
    [MatrixDataSource]
    public async Task DirectRegistrationOfDeclaredKeyIsRejected([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool directFirst) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => {
                if (directFirst) services.AddKeyedSingleton<IEventStore, InMemoryEventStore>(Retail);
                DeclareAccounts(services.AddEventStore<InMemoryEventStore>(Retail), Retail);
                if (!directFirst) services.AddKeyedSingleton<IEventStore, InMemoryEventStore>(Retail);
            }
        );

        var exception = await Should.ThrowAsync<PersistenceConfigurationException>(() => host.StartAsync());

        exception.Message.ShouldContain("IEventStore of store 'retail' is registered directly");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DirectRegistrationOfAnotherKeyIsAccepted(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => DeclareAccounts(services.AddEventStore<InMemoryEventStore>(Retail), Retail)
            .AddEventStore<InMemoryEventStore>(Business)
            .AddKeyedSingleton<IEventStore, InMemoryEventStore>(Business)
            .AddSingleton<IEventStore, InMemoryEventStore>()
        );

        await host.StartAsync();
        await host.StopAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DuplicateRolesAreAllowedInStoresWithoutDeclarations(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => {
                DeclareAccounts(services.AddEventStore<InMemoryEventStore>(Retail), Retail);
                services.AddEventReaderWriter<InMemoryEventStore>(Business).AddEventWriter<DisposableStore>(Business);
                services.AddEventReaderWriter<InMemoryEventStore>().AddEventWriter<DisposableStore>();
            }
        );

        await host.StartAsync();
        await host.StopAsync();
    }

    // Rejected commands

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CommandRoutedToStoreWithoutDeclarationFailsBeforeIO(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       retail      = new InMemoryEventStore();
        var       business    = new RecordingStore();

        using var host = CreateHost(services => DeclareAccounts(services, Retail)
            .AddEventStore(Retail, _ => retail)
            .AddEventStore(Business, _ => business)
            .AddCommandService<RoutingService, AccountState>()
        );
        await host.StartAsync();

        var service = host.Services.GetRequiredService<ICommandService<AccountState>>();
        var result  = await service.Handle(new RoutedDeposit(Business, Id, 20), default);

        result.Exception.ShouldBeOfType<PersistenceConfigurationException>().Message.ShouldContain("has no stream declaration in store 'business'");
        business.Calls.ShouldBeEmpty();
        (await service.Handle(new RoutedDeposit(Retail, Id, 10), default)).ThrowIfError();
        (await ReadPayloads(retail, Stream)).ShouldBe([new DepositV2(10)]);
        await host.StopAsync();
    }

    [Test]
    [MatrixDataSource]
    public async Task MissingWriterIsNotTakenFromAnotherStore([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool declareDefault) {
        using var diagnostics  = new DiagnosticsSetting(tracing);
        var       reader       = new RecordingStore();
        var       defaultStore = new RecordingStore();
        var       other        = new RecordingStore();

        var services = DeclareAccounts(new ServiceCollection(), Retail)
            .AddEventStore(_ => defaultStore)
            .AddEventStore(Business, _ => other)
            .AddEventReader(Retail, _ => reader)
            .AddCommandService<KeyedReaderDefaultWriterService, AccountState>();
        if (declareDefault) services.AddPersistence().Stream<AccountId>("Account", AccountEventMap.Create(), stream => stream.For<AccountState>());
        await using var provider = Build(services);

        provider.GetKeyedService<IEventWriter>(Retail).ShouldBeNull();
        provider.GetKeyedService<IEventStore>(Retail).ShouldBeNull();
        var result = await provider.GetRequiredService<ICommandService<AccountState>>().Handle(new Deposit(Id, 10), default);

        result.Exception.ShouldBeOfType<PersistenceConfigurationException>()
            .Message.ShouldContain("Event reader is bound to store 'retail' and event writer is bound to the default store");
        reader.Calls.ShouldBeEmpty();
        defaultStore.Calls.ShouldBeEmpty();
        other.Calls.ShouldBeEmpty();
    }

    // Registration rules, with no declarations

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task KeyedStoreIsNotBoundWithoutDeclarations(bool tracing) {
        using var diagnostics    = new DiagnosticsSetting(tracing);
        await using var provider = Build(new ServiceCollection().AddEventStore<InMemoryEventStore>(Retail));

        var store = provider.GetRequiredKeyedService<IEventStore>(Retail);

        if (tracing) store.ShouldBeOfType<TracedEventStore>();
        else store.ShouldBeSameAs(provider.GetRequiredKeyedService<InMemoryEventStore>(Retail));
        provider.GetRequiredKeyedService<IEventReader>(Retail).ShouldBeSameAs(store);
        provider.GetRequiredKeyedService<IEventWriter>(Retail).ShouldBeSameAs(store);
        provider.GetService<PersistenceCatalog>().ShouldBeNull();
        provider.GetServices<IHostedService>().ShouldBeEmpty();
    }

    [Test]
    [MatrixDataSource]
    public async Task StoresAreIsolatedByKey(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool factory,
            [Matrix(true, false)] bool defaultFirst,
            [Matrix] Registration      registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = new ServiceCollection();
        string?[] keys        = defaultFirst ? [null, Retail, Business] : [Retail, Business, null];
        foreach (var key in keys) Register<InMemoryEventStore>(services, key, registration, factory, _ => new());
        await using var provider = Build(services);

        foreach (var key in keys) await Append(Get<IEventWriter>(provider, key), Stream, key ?? "default");

        foreach (var key in keys) {
            string[] expected = [key ?? "default"];
            (await ReadPayloads(Get<IEventReader>(provider, key), Stream)).ShouldBe(expected);
            (await ReadPayloads(Get<InMemoryEventStore>(provider, key), Stream)).ShouldBe(expected);
            if (registration == Registration.Store) (await ReadPayloads(Get<IEventStore>(provider, key), Stream)).ShouldBe(expected);
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task KeyedStoreIsNotRegisteredWhenEveryInterfaceIsSupplied(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool factory,
            [Matrix] Registration      registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       existing    = new InMemoryEventStore();

        var services = new ServiceCollection()
            .AddKeyedSingleton<IEventReader>(Retail, existing)
            .AddKeyedSingleton<IEventWriter>(Retail, existing)
            .AddKeyedSingleton<IEventStore>(Retail, existing);
        Register<UnconstructableStore>(services, Retail, registration, factory, _ => throw new InvalidOperationException());
        await using var provider = Build(services);

        services.ShouldNotContain(x => x.ServiceType == typeof(UnconstructableStore));
        provider.GetRequiredKeyedService<IEventReader>(Retail).ShouldBeSameAs(existing);
        provider.GetRequiredKeyedService<IEventWriter>(Retail).ShouldBeSameAs(existing);
        provider.GetRequiredKeyedService<IEventStore>(Retail).ShouldBeSameAs(existing);
    }

    [Test]
    [MatrixDataSource]
    public void NonSingletonStoreOfTheSameKeyIsRejected(
            [Matrix(true, false)] bool                                                  factory,
            [Matrix(ServiceLifetime.Scoped, ServiceLifetime.Transient)] ServiceLifetime lifetime,
            [Matrix] Registration                                                       registration
        ) {
        IServiceCollection services = new ServiceCollection();
        services.Add(new(typeof(InMemoryEventStore), Retail, typeof(InMemoryEventStore), lifetime));

        var exception = Should.Throw<InvalidOperationException>(() => Register<InMemoryEventStore>(services, Retail, registration, factory, _ => new()));

        exception.Message.ShouldContain($"{typeof(InMemoryEventStore)} is already registered as {lifetime.ToString().ToLowerInvariant()} with key 'retail'");
        services.Count.ShouldBe(1);
    }

    [Test]
    public async Task NonSingletonStoreOfAnotherKeyIsAccepted() {
        var services = new ServiceCollection()
            .AddTransient<InMemoryEventStore>()
            .AddKeyedScoped<InMemoryEventStore>(Business)
            .AddEventStore<InMemoryEventStore>(Retail);
        await using var provider = Build(services);

        await Append(provider.GetRequiredKeyedService<IEventWriter>(Retail), Stream, "written");

        (await ReadPayloads(provider.GetRequiredKeyedService<InMemoryEventStore>(Retail), Stream)).ShouldBe(["written"]);
    }

    [Test]
    [MatrixDataSource]
    public async Task EachKeyedStoreIsDisposedOnce(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool factory,
            [Matrix(true, false)] bool declare,
            [Matrix] Registration      registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = new ServiceCollection();
        string[]  keys        = [Retail, Business];

        foreach (var key in keys) {
            Register<DisposableStore>(services, key, registration, factory, _ => new());
            if (declare) DeclareAccounts(services, key);
        }

        DisposableStore[] stores;

        await using (var provider = Build(services)) {
            foreach (var key in keys) ResolveAll(provider, key);
            stores = [.. keys.Select(x => provider.GetRequiredKeyedService<DisposableStore>(x))];
        }

        stores[0].ShouldNotBeSameAs(stores[1]);
        stores.Select(x => x.Disposals).ShouldBe([1, 1]);
    }

    [Test]
    [MatrixDataSource]
    public async Task KeyedArchiveStoresAreDisposedOnce([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool declare) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = new ServiceCollection();
        string[]  keys        = [Retail, Business];

        foreach (var key in keys) {
            services.AddEventStore<DisposableStore, AsyncDisposableStore>(key);
            if (declare) DeclareAccounts(services, key);
        }

        List<ICountDisposals> stores = [];

        await using (var provider = Build(services)) {
            foreach (var key in keys) {
                ResolveAll(provider, key);
                stores.Add(provider.GetRequiredKeyedService<DisposableStore>(key));
                stores.Add(provider.GetRequiredKeyedService<AsyncDisposableStore>(key));
            }
        }

        stores.Distinct().Count().ShouldBe(4);
        stores.ShouldAllBe(x => x.Disposals == 1);
    }

    [Test]
    [MatrixDataSource]
    public void InvalidKeyIsRejected([Matrix(null, "", " ")] string? key, [Matrix] KeyedOverload overload) {
        var services = new ServiceCollection();

        var exception = Should.Throw<ArgumentException>(() => Call());

        exception.ParamName.ShouldBe("key");
        if (key == null) exception.ShouldBeOfType<ArgumentNullException>();
        else exception.ShouldBeOfType<ArgumentException>();
        services.ShouldBeEmpty();

        object Call()
            => overload switch {
                KeyedOverload.Reader              => services.AddEventReader<InMemoryEventStore>(key!),
                KeyedOverload.ReaderFactory       => services.AddEventReader(key!, _ => new InMemoryEventStore()),
                KeyedOverload.Writer              => services.AddEventWriter<InMemoryEventStore>(key!),
                KeyedOverload.WriterFactory       => services.AddEventWriter(key!, _ => new InMemoryEventStore()),
                KeyedOverload.ReaderWriter        => services.AddEventReaderWriter<InMemoryEventStore>(key!),
                KeyedOverload.ReaderWriterFactory => services.AddEventReaderWriter(key!, _ => new InMemoryEventStore()),
                KeyedOverload.Store               => services.AddEventStore<InMemoryEventStore>(key!),
                KeyedOverload.StoreFactory        => services.AddEventStore(key!, _ => new InMemoryEventStore()),
                KeyedOverload.Archive             => services.AddEventStore<InMemoryEventStore, InMemoryEventStore>(key!),
                KeyedOverload.ArchiveFactories    => services.AddEventStore(key!, _ => new InMemoryEventStore(), _ => new InMemoryEventStore()),
                KeyedOverload.Persistence         => services.AddPersistence(key!),
                KeyedOverload.StatePersistence    => services.AddPersistence<AccountState>(key!, AccountEventMap.Create()),
                _                                 => throw new ArgumentOutOfRangeException(nameof(overload)),
            };
    }

    [Test]
    [Arguments("getHotStore")]
    [Arguments("getArchive")]
    public void MissingArchiveStoreFactoryIsRejected(string parameter) {
        var                                  services = new ServiceCollection();
        Func<IServiceProvider, IEventStore>  hot      = parameter == "getHotStore" ? null! : _ => new InMemoryEventStore();
        Func<IServiceProvider, IEventReader> archive  = parameter == "getArchive" ? null! : _ => new InMemoryEventStore();

        Should.Throw<ArgumentNullException>(() => services.AddEventStore(Retail, hot, archive)).ParamName.ShouldBe(parameter);

        services.ShouldBeEmpty();
    }

    static IServiceCollection DeclareAccounts(IServiceCollection services, string key, string prefix = "Account") {
        services.AddPersistence(key).Stream<AccountId>(prefix, AccountEventMap.Create(), stream => stream.For<AccountState>());

        return services;
    }

    static void Register<T>(IServiceCollection services, string? key, Registration registration, bool factory, Func<IServiceProvider, T> create)
        where T : class, IEventStore {
        switch (registration) {
            case Registration.Store when key == null:
                if (factory) services.AddEventStore(create);
                else services.AddEventStore<T>();
                break;
            case Registration.Store:
                if (factory) services.AddEventStore(key, create);
                else services.AddEventStore<T>(key);
                break;
            case Registration.ReaderWriter when key == null:
                if (factory) services.AddEventReaderWriter(create);
                else services.AddEventReaderWriter<T>();
                break;
            case Registration.ReaderWriter:
                if (factory) services.AddEventReaderWriter(key, create);
                else services.AddEventReaderWriter<T>(key);
                break;
            case Registration.Separate when key == null:
                if (factory) services.AddEventReader(create).AddEventWriter(create);
                else services.AddEventReader<T>().AddEventWriter<T>();
                break;
            case Registration.Separate:
                if (factory) services.AddEventReader(key, create).AddEventWriter(key, create);
                else services.AddEventReader<T>(key).AddEventWriter<T>(key);
                break;
        }
    }

    static T Get<T>(IServiceProvider provider, string? key) where T : class
        => key == null ? provider.GetRequiredService<T>() : provider.GetRequiredKeyedService<T>(key);

    static void ResolveAll(IServiceProvider provider, string key) {
        provider.GetKeyedService<IEventReader>(key);
        provider.GetKeyedService<IEventWriter>(key);
        provider.GetKeyedService<IEventStore>(key);
    }

    static IHost CreateHost(Action<IServiceCollection> configure) => new HostBuilder().ConfigureServices(configure).Build();

    static ServiceProvider Build(IServiceCollection services)
        => services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    // The first event is only in the archive
    static async Task<(IEventStore Hot, IEventReader Archive)> CreateTiers() {
        var hot     = new InMemoryEventStore();
        var archive = new InMemoryEventStore();
        await Append(hot, Stream, new DepositV1(1250));
        await Append(archive, Stream, new DepositV1(1250));
        await hot.TruncateStream(Stream, new(0), new(0), default);

        return (hot, archive);
    }

    static async Task DepositOk(IServiceProvider provider, decimal amount)
        => (await provider.GetRequiredService<ICommandService<AccountState>>().Handle(new Deposit(Id, amount), default)).ThrowIfError();

    static async Task<decimal> LoadBalance(IEventReader reader) => (await reader.LoadState<AccountState, AccountId>(Id)).State.Balance.Value;

    static Task Append(IEventWriter writer, StreamName stream, object payload)
        => writer.AppendEvents(stream, ExpectedStreamVersion.NoStream, [new NewStreamEvent(Guid.NewGuid(), payload, new())], default);

    static async Task<object?[]> ReadPayloads(IEventReader reader, StreamName stream)
        => (await reader.ReadEvents(stream, StreamReadPosition.Start, 10, true, default)).Select(x => x.Payload).ToArray();

    public enum Registration { Store, ReaderWriter, Separate }

    public enum KeyedOverload {
        Reader,
        ReaderFactory,
        Writer,
        WriterFactory,
        ReaderWriter,
        ReaderWriterFactory,
        Store,
        StoreFactory,
        Archive,
        ArchiveFactories,
        Persistence,
        StatePersistence,
    }
}
