// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Diagnostics.Tracing;
using Eventuous.Sut.Domain.Accounts;
using Eventuous.Testing;
using Eventuous.Tests.DependencyInjection.Sut;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Eventuous.Tests.DependencyInjection;

// Diagnostics is process-wide. No other tests may observe the temporary setting.
[NotInParallel]
public class PersistenceRegistrationTests {
    const string TwoWriters  = "Event writer is registered more than once for the default store";
    const string TwoReaders  = "Event reader is registered more than once for the default store";
    const string NoEndpoints = "No event store, reader or writer is registered for the default store";
    const string LegacyMap   = "has both a stream declaration and a rule in StreamNameMap";

    static readonly AccountId  Id     = new("42");
    static readonly StreamName Stream = new("Account-42");

    // Stores

    [Test]
    [MatrixDataSource]
    public async Task DeclaredStreamServesCommandsAndDirectLoads([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool storeFirst) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();

        using var host = CreateHost(services => {
                if (storeFirst) services.AddEventStore(_ => raw);
                Declare(services);
                if (!storeFirst) services.AddEventStore(_ => raw);
                services.AddCommandService<AccountService, AccountState>();
            }
        );
        await host.StartAsync();

        var service = host.Services.GetRequiredService<ICommandService<AccountState>>();
        await DepositOk(service, 10);
        await DepositOk(service, 5);

        (await ReadPayloads(raw)).ShouldBe([new DepositV2(10), new DepositV2(5)]);

        var store = host.Services.GetRequiredService<IEventStore>();
        (await store.LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(15));
        (await store.LoadState<FraudDetectionState, AccountId>(Id)).State.DepositCount.ShouldBe(2);
        await host.StopAsync();
    }

    [Test]
    [MatrixDataSource]
    public async Task ReaderAndWriterShareTheProfile(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool declareFirst,
            [Matrix] Endpoints         endpoints
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       hot         = new InMemoryEventStore();
        var       archive     = new InMemoryEventStore();

        if (endpoints != Endpoints.ReaderWriter) {
            // The first event is only in the archive
            await Append(hot, new DepositV1(1250));
            await Append(archive, new DepositV1(1250));
            await hot.TruncateStream(Stream, new(0), new(0), default);
        }

        IServiceCollection services = new ServiceCollection();
        if (declareFirst) Declare(services);
        services.AddCommandService<AccountService, AccountState>();

        switch (endpoints) {
            case Endpoints.ReaderWriter:
                services.AddEventReaderWriter(_ => hot);
                break;
            case Endpoints.TieredReader:
                services.AddEventReader(_ => new TieredEventReader(hot, archive)).AddEventWriter(_ => hot);
                break;
            case Endpoints.StoreWithArchive:
                services.AddEventStore(_ => hot, _ => archive);
                break;
        }

        if (!declareFirst) Declare(services);
        await using var provider = Build(services);

        await DepositOk(provider.GetRequiredService<ICommandService<AccountState>>(), 7);

        (await ReadPayloads(hot)).ShouldBe([new DepositV2(7)]);
        var expected = endpoints == Endpoints.ReaderWriter ? 7m : 19.5m;
        (await provider.GetRequiredService<IEventReader>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(expected));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ArchiveStoreTypesUseTheProfile(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = new ServiceCollection().AddEventStore<InMemoryEventStore, DisposableStore>();
        await using var provider = Build(Declare(services));

        await Append(provider.GetRequiredService<DisposableStore>(), new DepositV1(1250));

        (await provider.GetRequiredService<IEventStore>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(12.5m));
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ReaderAloneSupportsDirectLoad(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();
        await Append(raw, new DepositV1(1250), new DepositV2(2));

        using var host = CreateHost(services => Declare(services).AddEventReader(_ => raw));
        await host.StartAsync();

        (await host.Services.GetRequiredService<IEventReader>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(14.5m));
        await host.StopAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task StateDeclarationKeepsTheStreamName(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();
        await Append(raw, new DepositV1(1250));

        var services = new ServiceCollection().AddEventStore(_ => raw).AddPersistence<AccountState>(AccountEventMap.Create());
        await using var provider = Build(services);

        (await provider.GetRequiredService<IEventStore>().LoadState<AccountState>(Stream)).State.Balance.ShouldBe(new(12.5m));
    }

    [Test]
    [MatrixDataSource]
    public async Task BoundStoreIsDisposedOnce([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool factory) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = Declare(new ServiceCollection());
        if (factory) services.AddEventStore<DisposableStore>(_ => new());
        else services.AddEventStore<DisposableStore>();
        DisposableStore store;

        await using (var provider = Build(services)) {
            store = provider.GetRequiredService<DisposableStore>();
            provider.GetRequiredService<IEventStore>();
            provider.GetRequiredService<IEventReader>();
            provider.GetRequiredService<IEventWriter>();
        }

        store.Disposals.ShouldBe(1);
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
        if (declareFirst) Declare(services);
        services.AddInterfaceFactory(registration, null, _ => raw);
        if (!declareFirst) Declare(services);

        await using (var provider = Build(services)) {
            var catalog = provider.GetRequiredService<PersistenceCatalog>();
            foreach (var type in registration.GetInterfaces()) provider.GetService(type).ShouldNotBeNull(type.Name);

            if (registration is InterfaceFactory.StoreAsReader or InterfaceFactory.StoreAsWriter) {
                // The other role can have another store
                Should.Throw<PersistenceConfigurationException>(() => provider.GetService<IEventStore>()).Message.ShouldContain("IEventStore can't be used");
            }
            else if (provider.GetService<IEventStore>() is { } store) {
                // Binding returns the same instance only when it's already bound to the same store
                store.WithPersistence(catalog).ShouldBeSameAs(store);
            }

            if (provider.GetService<IEventWriter>() is { } writer) {
                writer.WithPersistence(catalog).ShouldBeSameAs(writer);
                await Append(writer, new DepositV2(5));
                traces.Take().ShouldBe(tracing ? 1 : 0);
            }
            else {
                await Append(raw, new DepositV2(5));
            }

            (await ReadPayloads(raw)).ShouldBe([new DepositV2(5)]);

            if (provider.GetService<IEventReader>() is { } reader) {
                reader.WithPersistence(catalog).ShouldBeSameAs(reader);
                traces.Take();
                await ReadPayloads(reader);
                traces.Take().ShouldBe(tracing ? 1 : 0);
                (await reader.LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(5));
            }
        }

        raw.Disposals.ShouldBe(1);
    }

    [Test]
    [MatrixDataSource]
    public async Task CommandUsesTheStoreFromInterfaceFactory(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool declareFirst,
            [Matrix(true, false)] bool separate
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new DisposableStore();
        var       services    = new ServiceCollection().AddCommandService<AccountService, AccountState>();
        if (declareFirst) Declare(services);
        if (separate) services.AddEventReader(GetStore).AddEventWriter(GetStore);
        else services.AddEventStore<IEventStore>(_ => raw);
        if (!declareFirst) Declare(services);

        await using (var provider = Build(services)) {
            await DepositOk(provider.GetRequiredService<ICommandService<AccountState>>(), 10);
            (await ReadPayloads(raw)).ShouldBe([new DepositV2(10)]);
        }

        raw.Disposals.ShouldBe(1);

        IEventStore GetStore(IServiceProvider _) => raw;
    }

    [Test]
    [MatrixDataSource]
    public async Task SecondFactoryOfTheSameTypeIsRejected(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool declareFirst,
            [Matrix(true, false)] bool readerFirst,
            [Matrix] FirstRegistration first
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = new ServiceCollection();
        if (declareFirst) Declare(services);
        AddReaderAndWriter(services, new(), new(), readerFirst, first);
        if (!declareFirst) Declare(services);
        await using var provider = Build(services);

        // The outcome must not depend on the attempt
        for (var i = 0; i < 2; i++) {
            Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<IEventWriter>()).Message.ShouldSatisfyAllConditions(
                x => x.ShouldContain($"creates the event {(readerFirst ? "writer" : "reader")} of the default store has no effect"),
                x => x.ShouldContain((first == FirstRegistration.InterfaceFactory ? typeof(IEventStore) : typeof(InMemoryEventStore)).FullName!),
                x => x.ShouldContain(nameof(ServiceCollectionExtensions.AddEventReaderWriter))
            );
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task SecondFactoryOfTheSameTypeIsIgnoredWithoutDeclarations(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool readerFirst,
            [Matrix(true, false)] bool byInterface
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       reader      = new InMemoryEventStore();
        var       writer      = new InMemoryEventStore();
        var       services    = new ServiceCollection();
        AddReaderAndWriter(services, reader, writer, readerFirst, byInterface ? FirstRegistration.InterfaceFactory : FirstRegistration.Factory);
        // Declarations of another store don't change it
        services.AddEventStore<InMemoryEventStore>("retail").AddPersistence("retail");
        await using var provider = Build(services);
        provider.GetRequiredService<PersistenceCatalog>();

        await Append(provider.GetRequiredService<IEventWriter>(), new DepositV2(1));

        (await ReadPayloads(readerFirst ? reader : writer)).ShouldBe([new DepositV2(1)]);
        (await (readerFirst ? writer : reader).StreamExists(Stream, default)).ShouldBeFalse();
    }

    [Test]
    [MatrixDataSource]
    public async Task ReaderAndWriterOfOneTypeShareTheStore([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool factory, [Matrix(true, false)] bool mixed) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = Declare(new ServiceCollection().AddCommandService<AccountService, AccountState>());
        if (factory) services.AddEventReader(Create);
        else services.AddEventReader<InMemoryEventStore>();
        // The type overload uses the store that is already registered
        if (factory && !mixed) services.AddEventWriter(Create);
        else services.AddEventWriter<InMemoryEventStore>();
        await using var provider = Build(services);

        await DepositOk(provider.GetRequiredService<ICommandService<AccountState>>(), 10);

        (await ReadPayloads(provider.GetRequiredService<InMemoryEventStore>())).ShouldBe([new DepositV2(10)]);

        static InMemoryEventStore Create(IServiceProvider _) => new();
    }

    [Test]
    [MatrixDataSource]
    public async Task FactoriesOfDifferentTypesKeepTheirStores([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool declareFirst) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       replica     = new InMemoryEventStore();
        var       primary     = new InMemoryEventStore();
        await Append(replica, new DepositV2(1));
        var services = new ServiceCollection();
        if (declareFirst) Declare(services);
        services.AddEventReader<IEventReader>(_ => replica).AddEventWriter<IEventWriter>(_ => primary);
        if (!declareFirst) Declare(services);
        await using var provider = Build(services);

        await Append(provider.GetRequiredService<IEventWriter>(), new DepositV2(2));

        (await provider.GetRequiredService<IEventReader>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(1));
        (await ReadPayloads(primary)).ShouldBe([new DepositV2(2)]);
    }

    [Test]
    [MatrixDataSource]
    public async Task ReplicaIsNotUsedAsStore(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool declareFirst,
            [Matrix(true, false)] bool readerFirst
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       replica     = new InMemoryEventStore();
        var       primary     = new InMemoryEventStore();
        await Append(replica, new DepositV2(1));
        var services = new ServiceCollection();
        if (declareFirst) Declare(services);
        if (!readerFirst) services.AddEventWriter(_ => primary);
        services.AddEventReader<IEventStore>(_ => replica);
        if (readerFirst) services.AddEventWriter(_ => primary);
        if (!declareFirst) Declare(services);
        await using var provider = Build(services);

        Should.Throw<PersistenceConfigurationException>(() => provider.GetService<IEventStore>()).Message.ShouldContain("only registered as the event reader");
        await Append(provider.GetRequiredService<IEventWriter>(), new DepositV2(2));

        (await provider.GetRequiredService<IEventReader>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(1));
        (await ReadPayloads(primary)).ShouldBe([new DepositV2(2)]);
    }

    [Test]
    [MatrixDataSource]
    public async Task ReplacedStoreIsNotUsed(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool declareFirst,
            [Matrix(true, false)] bool byInterface
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       original    = new InMemoryEventStore();
        var       replacement = new DisposableStore();
        var       services    = new ServiceCollection().AddCommandService<AccountService, AccountState>();
        if (declareFirst) Declare(services);
        if (byInterface) services.AddEventStore<IEventStore>(_ => original);
        else services.AddEventStore(_ => original);
        if (!declareFirst) Declare(services);

        services.RemoveAll<IEventStore>().RemoveAll<IEventReader>().RemoveAll<IEventWriter>();
        if (byInterface) services.AddEventStore<IEventStore>(_ => replacement);
        else services.AddEventStore(_ => replacement);
        await using var provider = Build(services);

        await DepositOk(provider.GetRequiredService<ICommandService<AccountState>>(), 10);

        (await ReadPayloads(replacement)).ShouldBe([new DepositV2(10)]);
        (await provider.GetRequiredService<IEventStore>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(10));
        (await original.StreamExists(Stream, default)).ShouldBeFalse();
    }

    [Test]
    [MatrixDataSource]
    public async Task ReplacementCanHaveAnotherFactoryKind(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool declare,
            [Matrix(true, false)] bool sameType
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       replacement = new InMemoryEventStore();
        var       services    = new ServiceCollection().AddEventStore<InMemoryEventStore>();
        if (declare) Declare(services);

        services.RemoveAll<IEventStore>().RemoveAll<IEventReader>().RemoveAll<IEventWriter>();
        if (sameType) services.AddEventStore(_ => replacement);
        else services.AddEventStore<IEventStore>(_ => replacement);
        await using var provider = Build(services);

        await Append(provider.GetRequiredService<IEventWriter>(), new DepositV2(1));

        (await ReadPayloads(replacement)).ShouldBe([new DepositV2(1)]);
        (await ReadPayloads(provider.GetRequiredService<IEventReader>())).ShouldBe([new DepositV2(1)]);
        (await ReadPayloads(provider.GetRequiredService<IEventStore>())).ShouldBe([new DepositV2(1)]);
    }

    [Test]
    [MatrixDataSource]
    public async Task StoreWithRemovedWriterIsOnlyRead([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool declareFirst) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       replica     = new InMemoryEventStore();
        var       primary     = new InMemoryEventStore();
        var       services    = new ServiceCollection();
        if (declareFirst) Declare(services);
        services.AddEventReader(GetReplica).AddEventWriter(GetReplica);
        services.RemoveAll<IEventWriter>();
        services.AddEventWriter<IEventWriter>(_ => primary);
        if (!declareFirst) Declare(services);
        await using var provider = Build(services);

        Should.Throw<PersistenceConfigurationException>(() => provider.GetService<IEventStore>()).Message.ShouldContain("only registered as the event reader");
        await Append(provider.GetRequiredService<IEventWriter>(), new DepositV2(2));

        (await ReadPayloads(primary)).ShouldBe([new DepositV2(2)]);

        IEventStore GetReplica(IServiceProvider _) => replica;
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ProviderBuiltBeforeReplacementFails(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       replica     = new InMemoryEventStore();
        var       services    = Declare(new ServiceCollection())
            .AddEventReader<IEventStore>(_ => replica)
            .AddEventWriter<IEventStore>(_ => new InMemoryEventStore());
        await using var before = Build(services);

        services.RemoveAll<IEventStore>().RemoveAll<IEventReader>().RemoveAll<IEventWriter>();
        services.AddEventStore<InMemoryEventStore>();
        await using var after = Build(services);

        // The registrations of the first provider have a conflict, but the collection no longer has them
        Should.Throw<PersistenceConfigurationException>(() => before.GetRequiredService<IEventWriter>()).Message.ShouldContain("was removed from the service collection");
        await Append(after.GetRequiredService<IEventWriter>(), new DepositV2(1));
        (await replica.StreamExists(Stream, default)).ShouldBeFalse();
    }

    [Test]
    public async Task ProviderUsedBeforeReplacementKeepsItsStore() {
        var             services = Declare(new ServiceCollection()).AddEventStore<InMemoryEventStore>();
        await using var provider = Build(services);
        provider.GetRequiredService<IEventReader>();

        services.RemoveAll<IEventStore>().RemoveAll<IEventReader>().RemoveAll<IEventWriter>();

        await Append(provider.GetRequiredService<IEventWriter>(), new DepositV2(1));
        (await ReadPayloads(provider.GetRequiredService<InMemoryEventStore>())).ShouldBe([new DepositV2(1)]);
    }

    [Test]
    [MatrixDataSource]
    public async Task LaterStoreHidingTheFactoryIsRejected([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool replace) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = Declare(new ServiceCollection()).AddEventReaderWriter<IEventStore>(_ => new InMemoryEventStore());
        var       raw         = ServiceDescriptor.Singleton<IEventStore>(new InMemoryEventStore());
        if (replace) services.Replace(raw);
        else services.Add(raw);
        await using var provider = Build(services);

        Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<IEventWriter>())
            .Message.ShouldContain("IEventStore of the default store is registered directly");
    }

    [Test]
    public async Task AnotherCatalogIsRejected() {
        var services = Declare(new ServiceCollection()).AddEventStore<InMemoryEventStore>();
        services.AddSingleton(PersistenceCatalog.Create(_ => { }, new TypeMapper()));
        await using var provider = Build(services);

        Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<IEventStore>())
            .Message.ShouldContain("Another PersistenceCatalog is registered");
    }

    [Test]
    [Arguments("deposit", null, "its name is deposit")]
    [Arguments(null, "account.deposited.v2", "this name belongs to")]
    public async Task SerializerWithOtherNamesIsRejected(string? depositName, string? otherName, string reason) {
        var serializerMapper = new TypeMapper();
        if (depositName != null) serializerMapper.AddType<DepositV2>(depositName);
        if (otherName != null) serializerMapper.AddType<OtherId>(otherName);
        await using var provider = Build(CreateServicesWithSerializer(new TypeMapper(), serializerMapper));

        Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<IEventStore>()).Message.ShouldSatisfyAllConditions(
            x => x.ShouldContain("the event serializer uses another type mapper"),
            x => x.ShouldContain(reason)
        );
    }

    [Test]
    public async Task TransientSerializerWithOtherNamesIsRejected() {
        var serializerMapper = new TypeMapper();
        serializerMapper.AddType<DepositV2>("deposit");
        var services = Declare(new ServiceCollection()).AddEventStore<InMemoryEventStore>();
        services.AddTransient<IEventSerializer>(_ => CreateSerializer(serializerMapper));
        await using var provider = Build(services);

        Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<IEventStore>()).Message.ShouldContain("its name is deposit");
    }

    [Test]
    public async Task SerializerWithOtherNamesOfPassThroughEventsIsRejected() {
        var typeMapper       = new TypeMapper();
        var serializerMapper = new TypeMapper();
        typeMapper.AddType<Credited>("credited");
        typeMapper.AddType<Debited>("debited");
        serializerMapper.AddType<Credited>("debited");
        serializerMapper.AddType<Debited>("credited");
        var services = CreateServicesWithSerializer(typeMapper, serializerMapper);
        services.AddPersistence<LedgerState>(AccountEventMap.Create());
        await using var provider = Build(services);

        Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<IEventStore>()).Message.ShouldContain("is stored as");
    }

    [Test]
    public async Task DefaultSerializerWithOtherNamesIsRejected() {
        var serializerMapper = new TypeMapper();
        serializerMapper.AddType<DepositV2>("deposit");
        EventSerializer.SetDefault(CreateSerializer(serializerMapper));

        try {
            await using var provider = Build(Declare(new ServiceCollection()).AddEventStore<InMemoryEventStore>());

            Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService<IEventStore>()).Message.ShouldContain("its name is deposit");
        }
        finally {
            EventSerializer.SetDefault(CreateSerializer(TypeMap.Instance));
        }
    }

    [Test]
    public async Task SerializerWithTheSameMapperIsAccepted() {
        var             typeMapper = new TypeMapper();
        await using var provider   = Build(CreateServicesWithSerializer(typeMapper, typeMapper));

        provider.GetRequiredService<IEventStore>().ShouldNotBeNull();
    }

    [Test]
    [MatrixDataSource]
    public async Task InterfaceFactoryIsUnchangedWithoutDeclarations([Matrix(true, false)] bool tracing, [Matrix] InterfaceFactory registration) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new DisposableStore();
        var       services    = new ServiceCollection().AddInterfaceFactory(registration, null, _ => raw);

        // The factory result is registered as the type that the factory returns
        var returned = registration switch {
            InterfaceFactory.Reader => typeof(IEventReader),
            InterfaceFactory.Writer => typeof(IEventWriter),
            _                       => typeof(IEventStore),
        };
        var expected = registration.GetInterfaces().Append(returned).Distinct().ToList();
        if (tracing && registration == InterfaceFactory.Store) expected.Add(typeof(TracedEventStore));

        await using (var provider = Build(services)) {
            services.Select(x => x.ServiceType).Where(x => x.Name != "PersistenceRegistrations").ShouldBe(expected, ignoreOrder: true);
            services.ShouldAllBe(x => !x.IsKeyedService);
            provider.GetRequiredService(returned).ShouldBeSameAs(raw);
            foreach (var type in expected.Where(x => x != returned)) provider.GetRequiredService(type).ShouldNotBeSameAs(raw);
        }

        raw.Disposals.ShouldBe(1);
    }

    [Test]
    [MatrixDataSource]
    public async Task StoreRegisteredByUserIsUsedInsteadOfInterfaceFactory([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool declareFirst) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       own         = new InMemoryEventStore();
        var       services    = new ServiceCollection().AddSingleton<IEventStore>(own);
        if (declareFirst) Declare(services);
        services.AddEventReader<IEventStore>(_ => throw new InvalidOperationException());
        if (!declareFirst) Declare(services);
        await using var provider = Build(services);
        await Append(own, new DepositV2(3));

        provider.GetServices<IEventStore>().ShouldHaveSingleItem().ShouldBeSameAs(own);
        (await provider.GetRequiredService<IEventReader>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(3));
    }

    [Test]
    public async Task InterfaceFactoryRemovedByUserIsNotRestored() {
        var services = new ServiceCollection().AddEventReader<IEventReader>(_ => throw new InvalidOperationException());
        services.RemoveAll<IEventReader>();
        var own = new InMemoryEventStore();
        services.AddSingleton<IEventReader>(own);

        await using var provider = Build(Declare(services));

        provider.GetServices<IEventReader>().ShouldHaveSingleItem().ShouldBeSameAs(own);
    }

    // Command services

    [Test]
    [MatrixDataSource]
    public async Task CommandServiceRegistrationSuppliesTheCatalog(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool factory,
            [Matrix(true, false)] bool declareFirst,
            [Matrix(true, false)] bool byInterface
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();
        var       services    = new ServiceCollection().AddEventStore(_ => raw);
        if (declareFirst) Declare(services);
        if (factory) services.AddCommandService<ResolverOnlyService, AccountState>(sp => new(sp.GetRequiredService<InMemoryEventStore>()));
        else services.AddCommandService<ResolverOnlyService, AccountState>();
        if (!declareFirst) Declare(services);
        await using var provider = Build(services);

        ICommandService<AccountState> service = byInterface
            ? provider.GetRequiredService<ICommandService<AccountState>>()
            : provider.GetRequiredService<ResolverOnlyService>();
        var result = await service.Handle(new Deposit(Id, 10), default);

        // Without the catalog, the service would report that there is none
        result.Exception.ShouldBeOfType<PersistenceConfigurationException>().Message.ShouldContain("is not bound to the persistence catalog");
        (await raw.StreamExists(Stream, default)).ShouldBeFalse();
    }

    [Test]
    [MatrixDataSource]
    public async Task CustomCommandServiceGetsTheCatalogOnce([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool factory) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = Declare(new ServiceCollection().AddEventStore<InMemoryEventStore>());
        AddCustomService(services, factory);
        await using var provider = Build(services);

        provider.GetRequiredService<ICommandService<AccountState>>();

        provider.GetRequiredService<CustomService>().Catalogs.ShouldHaveSingleItem().ShouldBeSameAs(provider.GetRequiredService<PersistenceCatalog>());
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task CustomCommandServiceIsNotBoundWithoutDeclarations(bool factory) {
        var services = new ServiceCollection().AddEventStore<InMemoryEventStore>();
        AddCustomService(services, factory);
        await using var provider = Build(services);

        provider.GetRequiredService<CustomService>().Catalogs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task PlainSingletonGetsTheCatalogFromTheStore(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();
        var       services    = Declare(new ServiceCollection().AddEventStore(_ => raw).AddSingleton<AccountService>());
        await using var provider = Build(services);

        await DepositOk(provider.GetRequiredService<AccountService>(), 10);

        (await ReadPayloads(raw)).ShouldBe([new DepositV2(10)]);
    }

    [Test]
    [MatrixDataSource]
    public async Task ServiceWithStoreAndReaderWriterConstructorsIsActivated([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool store) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = Declare(new ServiceCollection().AddCommandService<StoreOrReaderWriterService, AccountState>());
        if (store) services.AddEventStore<InMemoryEventStore>();
        else services.AddEventReaderWriter<InMemoryEventStore>();
        await using var provider = Build(services);

        var service = provider.GetRequiredService<StoreOrReaderWriterService>();

        service.Constructor.ShouldBe("reader and writer");
        await DepositOk(service, 10);
    }

    [Test]
    public void ContainerActivatesTheServiceWithoutDeclarations() {
        var services = new ServiceCollection().AddEventStore<InMemoryEventStore>().AddCommandService<MissingDependencyService, AccountState>();

        services.Single(x => x.ServiceType == typeof(MissingDependencyService)).ShouldSatisfyAllConditions(
            x => x.ImplementationType.ShouldBe(typeof(MissingDependencyService)),
            x => x.Lifetime.ShouldBe(ServiceLifetime.Singleton)
        );
        Should.Throw<AggregateException>(() => Build(services)).Message.ShouldContain(nameof(IMissingDependency));
    }

    [Test]
    public void DeclarationsReplaceServiceRegistrationsInPlace() {
        // The same service can be registered twice, and both registrations are resolvable
        var services = new ServiceCollection()
            .AddCommandService<CustomService, AccountState>()
            .AddCommandService<CustomService, AccountState>();
        var before = services.ToArray();

        Declare(services);

        for (var i = 0; i < before.Length; i++) {
            if (before[i].ServiceType == typeof(CustomService)) {
                services[i].ServiceType.ShouldBe(typeof(CustomService));
                services[i].Lifetime.ShouldBe(ServiceLifetime.Singleton);
                services[i].ImplementationFactory.ShouldNotBeNull();
            }
            else {
                services[i].ShouldBeSameAs(before[i]);
            }
        }
    }

    [Test]
    public async Task ServiceRegistrationRemovedByUserIsNotRestored() {
        var services = new ServiceCollection().AddEventStore<InMemoryEventStore>().AddCommandService<CustomService, AccountState>();
        services.RemoveAll<CustomService>();
        var own = new CustomService();
        services.AddSingleton(own);

        await using var provider = Build(Declare(services));

        provider.GetServices<CustomService>().ShouldHaveSingleItem().ShouldBeSameAs(own);
        own.Catalogs.ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task ServiceRegistrationAddedByUserIsKept(bool userFirst) {
        IServiceCollection services = new ServiceCollection().AddEventStore<InMemoryEventStore>();
        var                own      = ServiceDescriptor.Singleton<CustomService, CustomService>();
        if (userFirst) services.Add(own);
        services.AddCommandService<CustomService, AccountState>();
        if (!userFirst) services.Add(own);

        await using var provider = Build(Declare(services));

        services.ShouldContain(own);
        var bound = provider.GetServices<CustomService>().Select(x => x.Catalogs.Count).ToArray();
        bound.ShouldBe(userFirst ? [0, 1] : [1, 0]);
    }

    [Test]
    public async Task ServiceActivationMatchesTheContainer() {
        var audit = new InMemoryEventStore();

        // Declarations change how the service is created
        await using var provider = Build(
            Declare(Register(new ServiceCollection()))
                .AddCommandService<OptionalDependencyService, AccountState>()
                .AddCommandService<OverloadedService, AccountState>()
                .AddCommandService<KeyedDependencyService, AccountState>()
        );

        await using var container = Build(
            Register(new ServiceCollection())
                .AddSingleton<OptionalDependencyService>()
                .AddSingleton<OverloadedService>()
                .AddSingleton<KeyedDependencyService>()
        );

        foreach (var current in new[] { provider, container }) {
            current.GetRequiredService<OptionalDependencyService>().Missing.ShouldBeNull();
            current.GetRequiredService<OverloadedService>().Constructor.ShouldBe("store and mapper");
            current.GetRequiredService<KeyedDependencyService>().Audit.ShouldBeSameAs(audit);
        }

        IServiceCollection Register(IServiceCollection services)
            => services.AddEventStore<InMemoryEventStore>().AddSingleton<ITypeMapper>(new TypeMapper()).AddKeyedSingleton<IEventStore>("audit", audit);
    }

    // Catalog

    [Test]
    public async Task CatalogIsInjectable() {
        await using var provider = Build(Declare(new ServiceCollection().AddEventStore<InMemoryEventStore>().AddSingleton<CatalogUser>()));

        provider.GetRequiredService<CatalogUser>().Catalog.ShouldBeSameAs(provider.GetRequiredService<PersistenceCatalog>());
    }

    [Test]
    public async Task StoredTypesAreRegisteredBeforeHostedServicesStart() {
        var mapper   = new TypeMapper();
        var observer = new TypeObserver(mapper);

        using var host = CreateHost(services => {
                // Registered before the declarations, so it also starts before anything they add
                services.AddSingleton<IHostedService>(observer);
                services.AddSingleton<ITypeMapper>(mapper);
                Declare(services.AddEventStore<InMemoryEventStore>());
            }
        );
        await host.StartAsync();

        observer.TypeName.ShouldBe("account.deposited.v2");
        await host.StopAsync();
    }

    [Test]
    [MatrixDataSource]
    public async Task InvalidSetupIsRejected([Matrix(true, false)] bool tracing, [Matrix] InvalidSetup setup) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        using var host        = CreateHost(services => AddInvalidSetup(services, setup));

        var exception = await Should.ThrowAsync<PersistenceConfigurationException>(() => host.StartAsync());

        exception.Message.ShouldContain(GetReason(setup));
    }

    [Test]
    [MatrixDataSource]
    public async Task InvalidSetupIsRejectedWithoutHost([Matrix(true, false)] bool tracing, [Matrix] InvalidSetup setup) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        await using var provider = Build(AddInvalidSetup(new ServiceCollection(), setup));
        // There's nothing to resolve but the catalog when no endpoints are registered
        var service = setup switch {
            InvalidSetup.NoEndpoints                                      => typeof(PersistenceCatalog),
            InvalidSetup.WriterAfterReaderWriter or InvalidSetup.TwoReaders => typeof(IEventReader),
            _                                                             => typeof(IEventStore),
        };

        // The outcome must not depend on the attempt
        for (var i = 0; i < 2; i++) {
            Should.Throw<PersistenceConfigurationException>(() => provider.GetRequiredService(service)).Message.ShouldContain(GetReason(setup));
        }
    }

    [Test]
    [MatrixDataSource]
    public async Task DirectRegistrationIsRejected(
            [Matrix(true, false)] bool  tracing,
            [Matrix(true, false)] bool  directFirst,
            [Matrix(true, false)] bool  declareFirst,
            [Matrix] DirectRegistration direct
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();

        using var host = CreateHost(services => {
                if (declareFirst) Declare(services);
                if (directFirst) AddDirectly(services, direct, raw);
                services.AddEventStore<DisposableStore>();
                if (!directFirst) AddDirectly(services, direct, raw);
                if (!declareFirst) Declare(services);
            }
        );

        var exception = await Should.ThrowAsync<PersistenceConfigurationException>(() => host.StartAsync());

        var type = direct switch {
            DirectRegistration.Reader => nameof(IEventReader),
            DirectRegistration.Writer => nameof(IEventWriter),
            _                         => nameof(IEventStore),
        };
        exception.Message.ShouldContain($"{type} of the default store is registered directly");
        exception.Message.ShouldContain($"Remove that registration, and register the store using {nameof(ServiceCollectionExtensions.AddEventStore)}");
    }

#pragma warning disable CS0618 // Type or member is obsolete
    [Test]
    [MatrixDataSource]
    public async Task AggregateStoreBeforeEventStoreIsRejected([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool factory) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => {
                if (factory) services.AddAggregateStore(_ => new InMemoryEventStore());
                else services.AddAggregateStore<InMemoryEventStore>();
                Declare(services.AddEventStore<InMemoryEventStore>());
            }
        );

        var exception = await Should.ThrowAsync<PersistenceConfigurationException>(() => host.StartAsync());

        exception.Message.ShouldContain("IEventStore of the default store is registered directly");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task AggregateStoreAfterEventStoreUsesTheDeclaration(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);

        using var host = CreateHost(services => Declare(services.AddEventStore<InMemoryEventStore>().AddAggregateStore<InMemoryEventStore>()));
        await host.StartAsync();

        var account = new BankAccount();
        account.Deposit(10);
        await host.Services.GetRequiredService<IAggregateStore>().Store<BankAccount, AccountState, AccountId>(account, Id, default);

        var raw = host.Services.GetRequiredService<InMemoryEventStore>();
        (await ReadPayloads(raw)).ShouldBe([new DepositV2(10)]);
        (await raw.StreamExists(new("BankAccount-42"), default)).ShouldBeFalse();
        await host.StopAsync();
    }
#pragma warning restore CS0618

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DirectRegistrationHiddenByStoreWithArchiveIsAccepted(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       direct      = new InMemoryEventStore();
        var       hot         = new InMemoryEventStore();
        // The archive overloads don't preserve existing registrations, so the direct one isn't used
        var services = new ServiceCollection().AddSingleton<IEventStore>(direct).AddEventStore(_ => hot, _ => new InMemoryEventStore());
        await using var provider = Build(Declare(services));

        var account = new BankAccount();
        account.Deposit(10);
        await provider.GetRequiredService<IEventStore>().StoreAggregate<BankAccount, AccountState, AccountId>(account, Id);

        (await ReadPayloads(hot)).ShouldBe([new DepositV2(10)]);
        (await direct.StreamExists(new("BankAccount-42"), default)).ShouldBeFalse();
    }

    [Test]
    [MatrixDataSource]
    public async Task DirectRegistrationIsKeptWithoutDeclarations([Matrix(true, false)] bool tracing, [Matrix(true, false)] bool directFirst) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       raw         = new InMemoryEventStore();
        var       services    = new ServiceCollection();
        if (directFirst) services.AddSingleton<IEventStore>(raw);
        services.AddEventStore<InMemoryEventStore>();
        if (!directFirst) services.AddSingleton<IEventStore>(raw);
        // Declarations of another store don't change it
        Declare(services.AddEventStore<InMemoryEventStore>("retail"), "retail");
        await using var provider = Build(services);

        provider.GetRequiredService<PersistenceCatalog>();

        provider.GetRequiredService<IEventStore>().ShouldBeSameAs(raw);
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task UnrelatedStreamNameMapIsAccepted(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       map         = new StreamNameMap();
        map.Register<OtherId>(id => new($"Other-{id}"));

        using var host = CreateHost(services => Declare(services.AddEventStore<InMemoryEventStore>().AddSingleton(map)));

        await host.StartAsync();
        await host.StopAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TwoHostsWithTheSameDeclarationsStart(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        using var first       = CreateHost(services => Declare(services.AddEventStore<InMemoryEventStore>()));
        using var second      = CreateHost(services => Declare(services.AddEventStore<InMemoryEventStore>()));

        await first.StartAsync();
        await second.StartAsync();

        second.Services.GetRequiredService<PersistenceCatalog>().ShouldNotBeSameAs(first.Services.GetRequiredService<PersistenceCatalog>());
        await second.StopAsync();
        await first.StopAsync();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task TwoProvidersOfOneCollectionWork(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       services    = Declare(new ServiceCollection().AddEventStore<InMemoryEventStore>());

        for (var i = 0; i < 2; i++) {
            await using var provider = Build(services);
            await Append(provider.GetRequiredService<InMemoryEventStore>(), new DepositV2(3));
            (await provider.GetRequiredService<IEventStore>().LoadState<AccountState, AccountId>(Id)).State.Balance.ShouldBe(new(3));
        }
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public void DeclarationsInCopiedCollectionAreRejected(bool declareInCopy) {
        // Copies share the declarations, but only one of the collections has the catalog
        IServiceCollection original = new ServiceCollection().AddEventStore<InMemoryEventStore>();
        IServiceCollection copy     = new ServiceCollection();
        foreach (var descriptor in original) copy.Add(descriptor);
        var (declared, other) = declareInCopy ? (copy, original) : (original, copy);
        declared.AddPersistence();

        var exception = Should.Throw<PersistenceConfigurationException>(() => other.AddPersistence());

        exception.Message.ShouldContain("copy of another service collection");
        // The collection with the catalog isn't affected
        Should.NotThrow(() => Declare(declared));
    }

    // Without declarations

    [Test]
    public async Task StoreIsOnlyTracedWithoutDeclarations() {
        using var diagnostics = new DiagnosticsSetting(true);
        var       services    = new ServiceCollection().AddEventStore<InMemoryEventStore>();
        await using var provider = Build(services);

        provider.GetRequiredService<IEventStore>().ShouldBeOfType<TracedEventStore>();
        provider.GetRequiredService<IEventReader>().ShouldBeSameAs(provider.GetRequiredService<IEventStore>());
        provider.GetRequiredService<IEventWriter>().ShouldBeSameAs(provider.GetRequiredService<IEventStore>());
        provider.GetService<PersistenceCatalog>().ShouldBeNull();
        provider.GetServices<IHostedService>().ShouldBeEmpty();
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task DuplicateRolesAreAllowedWithoutDeclarations(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var       first       = new InMemoryEventStore();
        var       second      = new DisposableStore();

        using var host = CreateHost(services => services.AddEventReaderWriter(_ => first).AddEventWriter(_ => second).AddEventReader(_ => second));
        await host.StartAsync();

        await Append(host.Services.GetRequiredService<IEventWriter>(), new DepositV2(1));

        (await ReadPayloads(first)).ShouldBe([new DepositV2(1)]);
        await host.StopAsync();
    }

    static IServiceCollection Declare(IServiceCollection services, string? key = null) {
        var persistence = key == null ? services.AddPersistence() : services.AddPersistence(key);
        persistence.Stream<AccountId>("Account", AccountEventMap.Create(), stream => stream.For<AccountState>().For<FraudDetectionState>());

        return services;
    }

    static IServiceCollection CreateServicesWithSerializer(ITypeMapper typeMapper, ITypeMapper serializerMapper)
        => Declare(new ServiceCollection())
            .AddEventStore<InMemoryEventStore>()
            .AddSingleton(typeMapper)
            .AddSingleton<IEventSerializer>(CreateSerializer(serializerMapper));

    // This serializer doesn't become the default one, and nothing is serialized, so it doesn't need the context
    static DefaultStaticEventSerializer CreateSerializer(ITypeMapper typeMapper) => new(null!, typeMapper);

    static void AddDirectly(IServiceCollection services, DirectRegistration direct, InMemoryEventStore store) {
        switch (direct) {
            case DirectRegistration.Store:
                services.AddSingleton<IEventStore>(store);
                break;
            case DirectRegistration.Reader:
                services.AddSingleton<IEventReader>(store);
                break;
            case DirectRegistration.Writer:
                services.AddSingleton<IEventWriter>(store);
                break;
        }
    }

    static void AddReaderAndWriter(IServiceCollection services, InMemoryEventStore reader, InMemoryEventStore writer, bool readerFirst, FirstRegistration first) {
        if (readerFirst) {
            AddFirst(() => services.AddEventReader<InMemoryEventStore>(), () => services.AddEventReader(_ => reader), () => services.AddEventReader<IEventStore>(_ => reader));
            if (first == FirstRegistration.InterfaceFactory) services.AddEventWriter<IEventStore>(_ => writer);
            else services.AddEventWriter(_ => writer);
        }
        else {
            AddFirst(() => services.AddEventWriter<InMemoryEventStore>(), () => services.AddEventWriter(_ => writer), () => services.AddEventWriter<IEventStore>(_ => writer));
            if (first == FirstRegistration.InterfaceFactory) services.AddEventReader<IEventStore>(_ => reader);
            else services.AddEventReader(_ => reader);
        }

        void AddFirst(Action byType, Action byFactory, Action byInterfaceFactory)
            => (first switch {
                FirstRegistration.Type    => byType,
                FirstRegistration.Factory => byFactory,
                _                         => byInterfaceFactory,
            })();
    }

    static IServiceCollection AddInvalidSetup(IServiceCollection services, InvalidSetup setup) {
        switch (setup) {
            case InvalidSetup.WriterAfterReaderWriter:
                services.AddEventReaderWriter<InMemoryEventStore>().AddEventWriter<DisposableStore>();
                break;
            case InvalidSetup.TwoReaders:
                services.AddEventReader<InMemoryEventStore>().AddEventReader<DisposableStore>();
                break;
            case InvalidSetup.TwoStoresWithArchive:
                services.AddEventStore<InMemoryEventStore>().AddEventStore<InMemoryEventStore, DisposableStore>();
                break;
            case InvalidSetup.LegacyMap:
                var map = new StreamNameMap();
                map.Register<AccountId>(id => new($"Legacy-{id}"));
                services.AddEventStore<InMemoryEventStore>().AddSingleton(map);
                break;
        }

        return Declare(services);
    }

    static string GetReason(InvalidSetup setup)
        => setup switch {
            InvalidSetup.WriterAfterReaderWriter => TwoWriters,
            InvalidSetup.LegacyMap               => LegacyMap,
            InvalidSetup.NoEndpoints             => NoEndpoints,
            _                                    => TwoReaders,
        };

    static void AddCustomService(IServiceCollection services, bool factory) {
        if (factory) services.AddCommandService<CustomService, AccountState>(_ => new());
        else services.AddCommandService<CustomService, AccountState>();
    }

    static IHost CreateHost(Action<IServiceCollection> configure) => new HostBuilder().ConfigureServices(configure).Build();

    static ServiceProvider Build(IServiceCollection services)
        => services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

    static async Task DepositOk(ICommandService<AccountState> service, decimal amount)
        => (await service.Handle(new Deposit(Id, amount), default)).ThrowIfError();

    static Task Append(IEventWriter writer, params object[] events)
        => writer.AppendEvents(Stream, ExpectedStreamVersion.NoStream, events.Select(x => new NewStreamEvent(Guid.NewGuid(), x, new())).ToArray(), default);

    static async Task<object?[]> ReadPayloads(IEventReader reader)
        => (await reader.ReadEvents(Stream, StreamReadPosition.Start, 10, true, default)).Select(x => x.Payload).ToArray();

    public enum DirectRegistration { Store, Reader, Writer }

    public enum FirstRegistration { Type, Factory, InterfaceFactory }

    public enum Endpoints { ReaderWriter, TieredReader, StoreWithArchive }

    public enum InvalidSetup { WriterAfterReaderWriter, TwoReaders, TwoStoresWithArchive, NoEndpoints, LegacyMap }

    class BankAccount : Aggregate<AccountState> {
        public void Deposit(decimal amount) => Apply(new Deposited(new(amount)));
    }

    record OtherId(string Value) : Id(Value);

    record Credited(decimal Amount);

    record Debited(decimal Amount);

    record LedgerState : State<LedgerState> {
        public LedgerState() {
            On<Credited>((s, _) => s);
            On<Debited>((s, _) => s);
        }
    }

    class CatalogUser(PersistenceCatalog catalog) {
        public PersistenceCatalog Catalog { get; } = catalog;
    }

    class TypeObserver(ITypeMapper mapper) : IHostedService {
        public string? TypeName { get; private set; }

        public Task StartAsync(CancellationToken cancellationToken) {
            TypeName = mapper.TryGetTypeName(typeof(DepositV2), out var name) ? name : null;

            return Task.CompletedTask;
        }

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
