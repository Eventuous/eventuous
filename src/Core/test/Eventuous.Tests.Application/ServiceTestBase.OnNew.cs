using Eventuous.Sut.App;
using Eventuous.Sut.Domain;
using Eventuous.Testing;

namespace Eventuous.Tests.Application;

public abstract partial class ServiceTestBase {
    [Test]
    public async Task Should_run_on_new_no_stream() {
        var cmd      = Helpers.GetBookRoom();
        var expected = new BookingEvents.RoomBooked(cmd.RoomId, cmd.CheckIn, cmd.CheckOut, cmd.Price);

        await CommandServiceFixture
            .ForService(() => CreateService(), Store)
            .Given(cmd.BookingId)
            .When(cmd)
            .ThenAsync(async result => {
                    await result.ResultIsOkAsync(async x => await Assert.That(x.Changes).HasCount(1));
                    result.FullStreamEventsAre(expected);
                }
            );
    }

    [Test]
    public async Task Should_fail_on_new_stream_exists() {
        var cmd  = Helpers.GetBookRoom();
        var seed = new BookingEvents.RoomBooked(cmd.RoomId, cmd.CheckIn, cmd.CheckOut, cmd.Price);

        await CommandServiceFixture
            .ForService(() => CreateService(), Store)
            .Given(cmd.BookingId, seed)
            .When(cmd)
            .Then(result => result.ResultIsError<OptimisticConcurrencyException>());
    }

    [Test]
    public async Task Should_execute_amended_append() {
        var seedCmd = Helpers.GetBookRoom();
        var seed    = new BookingEvents.RoomBooked(seedCmd.RoomId, seedCmd.CheckIn, seedCmd.CheckOut, seedCmd.Price);
        var cmd     = new Commands.ExecuteNoMatterWhat(seedCmd.BookingId);

        await CommandServiceFixture
            .ForService(() => CreateService(), Store)
            .Given(seedCmd.BookingId, seed)
            .When(cmd)
            .ThenAsync(async result => {
                    await result.ResultIsOkAsync(async x => await Assert.That(x.Changes).HasCount(1));
                    result.FullStreamEventsAre(seed, new BookingEvents.Executed());
                }
            );
    }
}
