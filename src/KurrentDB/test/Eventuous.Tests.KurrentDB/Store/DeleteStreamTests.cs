using Eventuous.Sut.Domain;
using Eventuous.Tests.Persistence.Base.Fixtures;

namespace Eventuous.Tests.KurrentDB.Store;

[ClassDataSource<StoreFixture>]
public class DeleteStreamTests {
    readonly StoreFixture _fixture;

    public DeleteStreamTests(StoreFixture fixture) {
        fixture.TypeMapper.RegisterKnownEventTypes(typeof(BookingEvents.BookingImported).Assembly);
        _fixture = fixture;
    }

    [Test]
    [Category("Store")]
    public async Task ShouldFailToDeleteOnWrongVersion(CancellationToken cancellationToken) {
        var stream = Helpers.GetStreamName();
        await _fixture.AppendEvent(stream, Helpers.CreateEvent(), ExpectedStreamVersion.NoStream);

        await Assert.That(() => _fixture.EventStore.DeleteStream(stream, new(3), cancellationToken)).Throws<OptimisticConcurrencyException>();
        await Assert.That(await _fixture.EventStore.StreamExists(stream, cancellationToken)).IsTrue();
    }
}
