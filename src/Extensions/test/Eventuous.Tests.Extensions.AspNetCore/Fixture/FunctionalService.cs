using Eventuous.Extensions.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace Eventuous.Tests.Extensions.AspNetCore.Fixture;

public record RoomState : State<RoomState>;

public static class RoomCommands {
    public const string OpenRoute = "room/open";
    public const string CloseRoute = "room/close";
    public const string RejectRoute = "room/reject";
    public const string ControllerCloseRoute = "room/controller/close";

    public record OpenRoom(string RoomId);

    public record CloseRoom(string RoomId);

    public record RejectRoom(string RoomId);
}

public class RoomService : CommandService<RoomState> {
    public RoomService(IEventStore store) : base(store) {
        On<RoomCommands.OpenRoom>()
            .InState(ExpectedState.New)
            .GetStream(cmd => GetStream(cmd.RoomId))
            .Act(_ => [new BookingEvents.Executed()]);

        On<RoomCommands.CloseRoom>()
            .InState(ExpectedState.Existing)
            .GetStream(cmd => GetStream(cmd.RoomId))
            .Act((_, _, _) => [new BookingEvents.BookingCancelled()]);

        On<RoomCommands.RejectRoom>()
            .InState(ExpectedState.Any)
            .GetStream(cmd => GetStream(cmd.RoomId))
            .Act((_, _, _) => throw new DomainException("Room is rejected"));
    }
}

public class RoomController(ICommandService<RoomState> service) : CommandHttpApiBase<RoomState>(service) {
    [HttpPost(RoomCommands.ControllerCloseRoute)]
    public async Task<IActionResult?> Close([FromBody] RoomCommands.CloseRoom cmd, CancellationToken cancellationToken)
        => (await Handle(cmd, cancellationToken)).Result;
}
