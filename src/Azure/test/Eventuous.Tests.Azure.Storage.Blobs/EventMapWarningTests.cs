using System.Collections.Concurrent;
using Azure.Storage.Blobs;
using Eventuous.Azure.Storage.Blobs;
using Eventuous.Subscriptions.Registrations;
using Eventuous.TestHelpers.TUnit;
using Microsoft.Extensions.DependencyInjection;

// The types are internal, as the generated context converters need access to them
// ReSharper disable MemberCanBePrivate.Global

namespace Eventuous.Tests.Azure.Storage.Blobs;

/// <summary>
/// Doesn't need the infrastructure, as nothing is projected.
/// </summary>
public class EventMapWarningTests {
    [Test]
    public async Task ProjectorKnowsEventMapsOfTheSubscription() {
        var warnings = new ConcurrentQueue<(int Id, string Type)>();

        using var listener = new TestEventListener(
            args => {
                if (args.EventId is 2 or 3) warnings.Enqueue((args.EventId, (string)args.Payload![0]!));
            },
            "eventuous-subscription"
        );

        await using var provider = new ServiceCollection().BuildServiceProvider();

        var map = EventMap.Create(x => x.Read<StoredForWarning, DomainForWarning>("stored-for-warning", _ => new()));

        var mapped = new Builder("mapped");
        mapped.UseEventMap(map).AddEventHandler(_ => new Projector<DomainForWarning>()).AddEventHandler(_ => new Projector<StoredForWarning>());
        mapped.Resolve(provider);

        // The listener gets events of other tests too
        await Assert.That(warnings.Where(IsOurs)).IsEquivalentTo([(3, typeof(StoredForWarning).FullName!)]);

        warnings.Clear();

        var unmapped = new Builder("unmapped");
        unmapped.AddEventHandler(_ => new Projector<DomainForWarning>());
        unmapped.Resolve(provider);

        await Assert.That(warnings.Where(IsOurs)).IsEquivalentTo([(2, nameof(DomainForWarning))]);

        return;

        static bool IsOurs((int Id, string Type) warning) => warning.Type.EndsWith("ForWarning");
    }

    internal record StoredForWarning;

    internal record DomainForWarning;

    sealed class State;

    sealed class Projector<T> : BlobStorageProjector<State> where T : class {
        // The client connects on first use
        public Projector() : base(new BlobContainerClient(new Uri("https://localhost/none")), null, new TypeMapper())
            => On<T>((state, _) => state);
    }

    sealed class Builder(string subscriptionId) : SubscriptionBuilder(new ServiceCollection(), subscriptionId) {
        public void Resolve(IServiceProvider provider) => ResolveHandlers(provider);
    }
}
