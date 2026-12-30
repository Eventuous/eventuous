namespace Eventuous.Tests.Application;

using Sut.Domain;

// ReSharper disable once UnusedType.Global
[InheritsTests]
public class FunctionalServiceTests : ServiceTestBase {
    protected override ICommandService<BookingState> CreateService(
            AmendEvent<ImportBooking>? amendEvent = null,
            IEventStore?               store      = null,
            AmendEvent?                amendAll   = null
        )
        => new ExtendedService(store ?? Store, TypeMap, amendEvent, amendAll);

    class ExtendedService : BookingFuncService {
        public ExtendedService(
                IEventStore                store,
                ITypeMapper?               typeMap,
                AmendEvent<ImportBooking>? amendEvent = null,
                AmendEvent?                amendAll   = null
            ) : base(store, typeMap, amendAll) {
            On<ImportBooking>()
                .InState(ExpectedState.Any)
                .GetStream(cmd => GetStream(cmd.BookingId))
                .AmendEvent(amendEvent ?? ((@event, _) => @event))
                .Act(ImportBooking);

            On<RunAction>()
                .InState(ExpectedState.Any)
                .GetStream(cmd => GetStream(cmd.BookingId))
                .Act(Run);

            return;

            static IEnumerable<object> ImportBooking(BookingState state, object[] events, ImportBooking cmd)
                => [new BookingEvents.BookingImported(cmd.RoomId, cmd.Price, cmd.CheckIn, cmd.CheckOut)];

            // An iterator, so the action runs when the service enumerates the events
            static IEnumerable<object> Run(BookingState state, object[] events, RunAction cmd) {
                cmd.Action();

                yield return new BookingEvents.Executed();
            }
        }
    }
}
