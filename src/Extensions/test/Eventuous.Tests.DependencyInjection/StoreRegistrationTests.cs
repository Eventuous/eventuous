using Eventuous.Diagnostics;
using Eventuous.Testing;
using Eventuous.Tests.DependencyInjection.Sut;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Shouldly;

namespace Eventuous.Tests.DependencyInjection;

// Diagnostics is process-wide. No other tests may observe the temporary setting.
[NotInParallel]
public class StoreRegistrationTests {
    [Test]
    [Arguments(false, false, Registration.Store)]
    [Arguments(false, true, Registration.Store)]
    [Arguments(true, false, Registration.Store)]
    [Arguments(true, true, Registration.Store)]
    [Arguments(false, false, Registration.ReaderWriter)]
    [Arguments(false, true, Registration.ReaderWriter)]
    [Arguments(true, false, Registration.ReaderWriter)]
    [Arguments(true, true, Registration.ReaderWriter)]
    [Arguments(false, false, Registration.Separate)]
    [Arguments(false, true, Registration.Separate)]
    [Arguments(true, false, Registration.Separate)]
    [Arguments(true, true, Registration.Separate)]
    public async Task WrittenEventsAreVisibleThroughEveryRegisteredInterface(bool tracing, bool factory, Registration registration) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var factoryCalls = 0;
        using var host = new HostBuilder().ConfigureServices(services => {
            Register<InMemoryEventStore>(services, registration, factory, _ => { factoryCalls++; return new(); });
        }).Build();
        await host.StartAsync();

        var writer = host.Services.GetRequiredService<IEventWriter>();
        var reader = host.Services.GetRequiredService<IEventReader>();
        var stream = new StreamName("shared-store");
        await Append(writer, stream, "first");
        (await Read(reader, stream)).ShouldBe(new[] { "first" });
        if (registration == Registration.Store) {
            var store = host.Services.GetRequiredService<IEventStore>();
            (await store.StreamExists(stream)).ShouldBeTrue();
            await Append(store, stream, "second", new(0));
            (await Read(reader, stream)).ShouldBe(new[] { "first", "second" });
        }

        using (var scope = host.Services.CreateScope()) {
            scope.ServiceProvider.GetRequiredService<IEventReader>().ShouldBeSameAs(reader);
            scope.ServiceProvider.GetRequiredService<IEventWriter>().ShouldBeSameAs(writer);
        }
        if (factory) factoryCalls.ShouldBe(1);
        await host.StopAsync();
    }

    [Test]
    [Arguments(false, false, true)]
    [Arguments(false, true, true)]
    [Arguments(true, false, true)]
    [Arguments(true, true, true)]
    [Arguments(false, false, false)]
    [Arguments(false, true, false)]
    [Arguments(true, false, false)]
    [Arguments(true, true, false)]
    public async Task StandaloneRegistrationUsesTheExistingBackingStore(bool tracing, bool factory, bool readerOnly) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var backing = new InMemoryEventStore();
        var stream = new StreamName("standalone-store");
        var factoryCalls = 0;
        using var host = new HostBuilder().ConfigureServices(services => {
            services.AddSingleton(backing);
            InMemoryEventStore Create(IServiceProvider _) { factoryCalls++; return new(); }
            if (readerOnly) {
                if (factory) services.AddEventReader<InMemoryEventStore>(Create);
                else services.AddEventReader<InMemoryEventStore>();
            }
            else {
                if (factory) services.AddEventWriter<InMemoryEventStore>(Create);
                else services.AddEventWriter<InMemoryEventStore>();
            }
        }).Build();
        await host.StartAsync();

        if (readerOnly) {
            await Append(backing, stream, "seeded");
            (await Read(host.Services.GetRequiredService<IEventReader>(), stream)).ShouldBe(new[] { "seeded" });
        }
        else {
            await Append(host.Services.GetRequiredService<IEventWriter>(), stream, "written");
            (await Read(backing, stream)).ShouldBe(new[] { "written" });
        }
        factoryCalls.ShouldBe(0);
        await host.StopAsync();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RepeatedRegistrationKeepsOneServiceAndOneFactory(bool tracing, bool factory) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var firstCalls = 0;
        var secondCalls = 0;
        using var host = new HostBuilder().ConfigureServices(services => {
            Register<InMemoryEventStore>(services, Registration.Store, factory, _ => { firstCalls++; return new(); });
            Register<InMemoryEventStore>(services, Registration.Store, factory, _ => { secondCalls++; return new(); });
        }).Build();
        await host.StartAsync();

        var writer = host.Services.GetServices<IEventWriter>().ShouldHaveSingleItem();
        var reader = host.Services.GetServices<IEventReader>().ShouldHaveSingleItem();
        var store = host.Services.GetServices<IEventStore>().ShouldHaveSingleItem();
        var stream = new StreamName("repeated-store");
        await Append(writer, stream, "once");
        (await Read(reader, stream)).ShouldBe(new[] { "once" });
        (await store.StreamExists(stream)).ShouldBeTrue();
        firstCalls.ShouldBe(factory ? 1 : 0);
        secondCalls.ShouldBe(0);
        await host.StopAsync();
    }

    [Test]
    [Arguments(false, false)]
    [Arguments(false, true)]
    [Arguments(true, false)]
    [Arguments(true, true)]
    public async Task RegistrationPreservesExplicitInterfaceOverrides(bool tracing, bool factory) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var existing = new InMemoryEventStore();
        var factoryCalls = 0;
        using var host = new HostBuilder().ConfigureServices(services => {
            services.AddSingleton<IEventStore>(existing);
            services.AddSingleton<IEventReader>(existing);
            services.AddSingleton<IEventWriter>(existing);
            Register<InMemoryEventStore>(services, Registration.Store, factory, _ => { factoryCalls++; return new(); });
        }).Build();
        await host.StartAsync();

        var stream = new StreamName("explicit-store");
        await Append(host.Services.GetRequiredService<IEventWriter>(), stream, "preserved");
        (await Read(existing, stream)).ShouldBe(new[] { "preserved" });
        host.Services.GetRequiredService<IEventReader>().ShouldBeSameAs(existing);
        host.Services.GetRequiredService<IEventStore>().ShouldBeSameAs(existing);
        factoryCalls.ShouldBe(0);
        await host.StopAsync();
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SkippedReaderDoesNotReceiveWrites(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var replica = new InMemoryEventStore();
        var primary = new InMemoryEventStore();
        var explicitReader = new InMemoryEventStore();
        await using var provider = new ServiceCollection()
            .AddSingleton<IEventReader>(explicitReader)
            .AddEventReader(_ => replica)
            .AddEventWriter(_ => primary)
            .BuildServiceProvider();

        var stream = new StreamName("skipped-reader");
        await Append(provider.GetRequiredService<IEventWriter>(), stream, "written");

        (await primary.StreamExists(stream, default)).ShouldBeTrue();
        (await replica.StreamExists(stream, default)).ShouldBeFalse();
        provider.GetRequiredService<IEventReader>().ShouldBeSameAs(explicitReader);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task SkippedWriterIsNotUsedForReads(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var primary = new InMemoryEventStore();
        var replica = new InMemoryEventStore();
        var explicitWriter = new InMemoryEventStore();
        await using var provider = new ServiceCollection()
            .AddSingleton<IEventWriter>(explicitWriter)
            .AddEventWriter(_ => primary)
            .AddEventReader(_ => replica)
            .BuildServiceProvider();

        var stream = new StreamName("skipped-writer");
        await Append(replica, stream, "replicated");

        (await Read(provider.GetRequiredService<IEventReader>(), stream)).ShouldBe(["replicated"]);
        provider.GetRequiredService<IEventWriter>().ShouldBeSameAs(explicitWriter);
    }

    [Test]
    [MatrixDataSource]
    public async Task UnusedStoreIsNotValidatedWhenEveryInterfaceIsSupplied([Matrix(true, false)] bool tracing, [Matrix] Registration registration) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var existing = new InMemoryEventStore();
        var services = new ServiceCollection()
            .AddSingleton<IEventReader>(existing)
            .AddSingleton<IEventWriter>(existing)
            .AddSingleton<IEventStore>(existing);
        Register<UnconstructableStore>(services, registration, false, _ => throw new InvalidOperationException());

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        provider.GetService<UnconstructableStore>().ShouldBeNull();
        provider.GetRequiredService<IEventStore>().ShouldBeSameAs(existing);
    }

    [Test]
    [MatrixDataSource]
    public async Task ContainerOwnedStoreIsDisposedOnce(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool factory,
            [Matrix(true, false)] bool asyncDisposal,
            [Matrix] Registration      registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var services = new ServiceCollection();
        if (asyncDisposal) Register(services, registration, factory, _ => new AsyncDisposableStore());
        else Register(services, registration, factory, _ => new DisposableStore());

        ICountDisposals store;

        await using (var provider = services.BuildServiceProvider()) {
            ResolveAll(provider);
            store = asyncDisposal ? provider.GetRequiredService<AsyncDisposableStore>() : provider.GetRequiredService<DisposableStore>();
        }

        store.Disposals.ShouldBe(1);
    }

    [Test]
    [MatrixDataSource]
    public async Task SuppliedStoreInstanceIsNotDisposed(
            [Matrix(true, false)] bool tracing,
            [Matrix(true, false)] bool factory,
            [Matrix(true, false)] bool asyncDisposal,
            [Matrix] Registration      registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var disposable = new DisposableStore();
        var asyncDisposable = new AsyncDisposableStore();
        var services = new ServiceCollection().AddSingleton(disposable).AddSingleton(asyncDisposable);
        if (asyncDisposal) Register(services, registration, factory, _ => new AsyncDisposableStore());
        else Register(services, registration, factory, _ => new DisposableStore());

        await using (var provider = services.BuildServiceProvider()) {
            ResolveAll(provider);
        }

        disposable.Disposals.ShouldBe(0);
        asyncDisposable.Disposals.ShouldBe(0);
    }

    [Test]
    public async Task NonDisposableStoreIsExposedDirectly() {
        using var diagnostics = new DiagnosticsSetting(false);
        await using var provider = new ServiceCollection().AddEventStore<InMemoryEventStore>().BuildServiceProvider();

        var store = provider.GetRequiredService<InMemoryEventStore>();
        provider.GetRequiredService<IEventStore>().ShouldBeSameAs(store);
        provider.GetRequiredService<IEventReader>().ShouldBeSameAs(store);
        provider.GetRequiredService<IEventWriter>().ShouldBeSameAs(store);
    }

    [Test]
    public async Task DisposableStoreGetsEveryCall() {
        using var diagnostics = new DiagnosticsSetting(false);
        var inner = new RecordingStore();
        await using var storeProvider = new ServiceCollection().AddEventStore(_ => inner).BuildServiceProvider();
        await using var readerWriterProvider = new ServiceCollection().AddEventReaderWriter(_ => inner).BuildServiceProvider();
        using var cts = new CancellationTokenSource();
        var token = cts.Token;
        var stream = new StreamName("forwarded");
        var version = new ExpectedStreamVersion(5);
        NewStreamEvent[] events = [new(Guid.NewGuid(), "event", new())];
        NewStreamAppend[] appends = [new(stream, version, events), new(new("other"), version, events)];

        var store = storeProvider.GetRequiredService<IEventStore>();
        store.ShouldNotBeSameAs(inner);

        foreach (var reader in new[] { store, storeProvider.GetRequiredService<IEventReader>(), readerWriterProvider.GetRequiredService<IEventReader>() }) {
            reader.ReadEvents(stream, new(3), 10, token).ShouldBeSameAs(RecordingStore.Forwards);
            LastCall().ShouldBe([nameof(IEventReader.ReadEvents), stream, new StreamReadPosition(3), 10, token]);
            reader.ReadEventsBackwards(stream, new(4), 11, token).ShouldBeSameAs(RecordingStore.Backwards);
            LastCall().ShouldBe([nameof(IEventReader.ReadEventsBackwards), stream, new StreamReadPosition(4), 11, token]);
        }

        foreach (var writer in new[] { store, storeProvider.GetRequiredService<IEventWriter>(), readerWriterProvider.GetRequiredService<IEventWriter>() }) {
            (await writer.AppendEvents(stream, version, events, token)).ShouldBe(RecordingStore.SingleResult);
            LastCall().ShouldBe([nameof(IEventWriter.AppendEvents), stream, version, events, token]);
            // The default implementation would make one call per stream and lose the atomicity
            (await writer.AppendEvents(appends, token)).ShouldBeSameAs(RecordingStore.MultiResult);
            LastCall().ShouldBe([nameof(IEventWriter.AppendEvents), appends, token]);
        }

        (await store.StreamExists(stream, token)).ShouldBeTrue();
        LastCall().ShouldBe([nameof(IEventStore.StreamExists), stream, token]);
        await store.TruncateStream(stream, new(6), version, token);
        LastCall().ShouldBe([nameof(IEventStore.TruncateStream), stream, new StreamTruncatePosition(6), version, token]);
        await store.DeleteStream(stream, version, token);
        LastCall().ShouldBe([nameof(IEventStore.DeleteStream), stream, version, token]);

        object[] LastCall() {
            var call = inner.Calls.ShouldHaveSingleItem();
            inner.Calls.Clear();

            return call;
        }
    }

    [Test]
    [MatrixDataSource]
    public void ExistingNonSingletonStoreIsRejected(
            [Matrix(true, false)] bool                                          tracing,
            [Matrix(true, false)] bool                                          factory,
            [Matrix(ServiceLifetime.Scoped, ServiceLifetime.Transient)] ServiceLifetime lifetime,
            [Matrix] Registration                                               registration
        ) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        IServiceCollection services = new ServiceCollection();
        services.Add(new(typeof(InMemoryEventStore), typeof(InMemoryEventStore), lifetime));

        var exception = Should.Throw<InvalidOperationException>(() => Register<InMemoryEventStore>(services, registration, factory, _ => new()));

        exception.Message.ShouldContain(nameof(InMemoryEventStore));
        exception.Message.ShouldContain(lifetime.ToString().ToLowerInvariant());
        services.Count.ShouldBe(1);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task NonSingletonStoreIsAcceptedWhenItIsNotUsed(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var shared = new InMemoryEventStore();
        var services = new ServiceCollection();
        // Only the last registration without a key provides the store
        services.AddTransient<InMemoryEventStore>();
        services.AddSingleton(shared);
        services.AddKeyedTransient<InMemoryEventStore>("other");
        services.AddEventStore<InMemoryEventStore>();
        // Every interface is there already, so the store isn't needed
        services.AddScoped<DisposableStore>();
        services.AddEventStore<DisposableStore>();
        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });

        var stream = new StreamName("accepted");
        await Append(provider.GetRequiredService<IEventWriter>(), stream, "written");

        (await Read(shared, stream)).ShouldBe(["written"]);
    }

    [Test]
    [Arguments(false)]
    [Arguments(true)]
    public async Task KeyedInterfaceDoesNotReplaceTheDefaultOne(bool tracing) {
        using var diagnostics = new DiagnosticsSetting(tracing);
        var keyed = new InMemoryEventStore();
        await using var provider = new ServiceCollection()
            .AddKeyedSingleton<IEventReader>("other", keyed)
            .AddEventReader<InMemoryEventStore>()
            .BuildServiceProvider();

        provider.GetRequiredService<IEventReader>().ShouldNotBeSameAs(keyed);
    }

    static void Register<T>(IServiceCollection services, Registration registration, bool factory, Func<IServiceProvider, T> create) where T : class, IEventStore {
        switch (registration) {
            case Registration.Store:
                if (factory) services.AddEventStore(create);
                else services.AddEventStore<T>();
                break;
            case Registration.ReaderWriter:
                if (factory) services.AddEventReaderWriter(create);
                else services.AddEventReaderWriter<T>();
                break;
            case Registration.Separate:
                if (factory) services.AddEventReader(create).AddEventWriter(create);
                else services.AddEventReader<T>().AddEventWriter<T>();
                break;
        }
    }

    static void ResolveAll(IServiceProvider provider) {
        provider.GetService<IEventReader>();
        provider.GetService<IEventWriter>();
        provider.GetService<IEventStore>();
    }

    static Task<AppendEventsResult> Append(IEventWriter writer, StreamName stream, string value, ExpectedStreamVersion? version = null)
        => writer.AppendEvents(stream, version ?? ExpectedStreamVersion.NoStream, new[] { new NewStreamEvent(Guid.NewGuid(), value, new()) }, default);

    static async Task<string[]> Read(IEventReader reader, StreamName stream)
        => (await reader.ReadEvents(stream, StreamReadPosition.Start, 10, true, default)).Select(x => (string)x.Payload!).ToArray();

    public enum Registration { Store, ReaderWriter, Separate }

    sealed class DiagnosticsSetting : IDisposable {
        readonly bool _previous = EventuousDiagnostics.Enabled;
        public DiagnosticsSetting(bool enabled) => Set(enabled);
        public void Dispose() => Set(_previous);
        static void Set(bool enabled) {
            if (enabled) EventuousDiagnostics.Enable();
            else EventuousDiagnostics.Disable();
        }
    }
}
