using Eventuous.Sut.Domain;
using Eventuous.Testing;

namespace Eventuous.Tests.Application;

public class ResolverNullCheckTests {
    [Test]
    public async Task ShouldFailAtCallTimeWhenNoReaderIsAvailable(CancellationToken cancellationToken) {
        var service = new NoStoreService();

        var exception = await Assert.That(async () => await service.Handle(Helpers.GetBookRoom(), cancellationToken)).Throws<ArgumentNullException>();

        await Assert.That(exception!.Message).Contains("Function to resolve event reader from BookRoom is not defined and no default reader is set");
    }

    [Test]
    public async Task ShouldFailAtCallTimeWhenNoWriterIsAvailable(CancellationToken cancellationToken) {
        var service = new NoWriterService();

        var exception = await Assert.That(async () => await service.Handle(Helpers.GetBookRoom(), cancellationToken)).Throws<ArgumentNullException>();

        await Assert.That(exception!.Message).Contains("Function to resolve event writer from BookRoom is not defined and no default writer is set");
        await Assert.That(service.Handled).IsFalse();
    }

    class NoWriterService : CommandService<Booking, BookingState, BookingId> {
        public bool Handled { get; private set; }

        public NoWriterService() : base(reader: new InMemoryEventStore(), writer: null) {
            On<Sut.App.Commands.BookRoom>()
                .InState(ExpectedState.New)
                .GetId(cmd => new(cmd.BookingId))
                .Act((_, _) => Handled = true);
        }
    }

    class NoStoreService : CommandService<Booking, BookingState, BookingId> {
        public NoStoreService() : base((IEventStore?)null) {
            On<Sut.App.Commands.BookRoom>()
                .InState(ExpectedState.New)
                .GetId(cmd => new(cmd.BookingId))
                .Act((_, _) => { });
        }
    }
}
