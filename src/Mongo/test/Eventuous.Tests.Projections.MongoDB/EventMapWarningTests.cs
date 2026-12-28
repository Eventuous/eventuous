using System.Collections.Concurrent;
using Eventuous.Projections.MongoDB;
using Eventuous.Projections.MongoDB.Tools;
using Eventuous.Subscriptions.Registrations;
using Eventuous.TestHelpers.TUnit;
using Microsoft.Extensions.DependencyInjection;
using MongoDB.Driver;

// The types are internal, as the generated context converters need access to them
// ReSharper disable MemberCanBePrivate.Global
// ReSharper disable ClassNeverInstantiated.Local

namespace Eventuous.Tests.Projections.MongoDB;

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

        // The client connects on first use
        using var client   = new MongoClient("mongodb://localhost");
        var       database = client.GetDatabase("none");

        var map = EventMap.Create(x => x.Read<StoredForWarning, DomainForWarning>("stored-for-warning", _ => new()));

        var mapped = new Builder("mapped");
        mapped.UseEventMap(map).AddEventHandler(_ => new Projector<DomainForWarning>(database)).AddEventHandler(_ => new Projector<StoredForWarning>(database));
        mapped.Resolve(provider);

        // The listener gets events of other tests too
        await Assert.That(warnings.Where(IsOurs)).IsEquivalentTo([(3, typeof(StoredForWarning).FullName!)]);

        warnings.Clear();

        var unmapped = new Builder("unmapped");
        unmapped.AddEventHandler(_ => new Projector<DomainForWarning>(database));
        unmapped.Resolve(provider);

        await Assert.That(warnings.Where(IsOurs)).IsEquivalentTo([(2, nameof(DomainForWarning))]);

        return;

        static bool IsOurs((int Id, string Type) warning) => warning.Type.EndsWith("ForWarning");
    }

    internal record StoredForWarning;

    internal record DomainForWarning;

    record WarningDocument(string Id) : ProjectedDocument(Id);

    sealed class Projector<T> : MongoProjector<WarningDocument> where T : class {
        public Projector(IMongoDatabase database) : base(database, null, new TypeMapper())
            => On<T>(_ => NoOp);
    }

    sealed class Builder(string subscriptionId) : SubscriptionBuilder(new ServiceCollection(), subscriptionId) {
        public void Resolve(IServiceProvider provider) => ResolveHandlers(provider);
    }
}
