using Microsoft.AspNetCore.Mvc.Testing;

namespace Eventuous.Tests.Extensions.AspNetCore;

using Fixture;
using static Fixture.RoomCommands;

[ClassDataSource<WebApplicationFactory<Program>>]
public class FunctionalServiceErrorTests(WebApplicationFactory<Program> factory) : TestBaseWithLogs {
    readonly ServerFixture _fixture = new(
        factory,
        services => {
            services.AddCommandService<RoomService, RoomState>();
            services.AddControllers().AddApplicationPart(typeof(RoomController).Assembly);
        },
        app => {
            app.MapControllers();

            app.MapCommands<RoomState>()
                .MapCommand<OpenRoom>(OpenRoute)
                .MapCommand<CloseRoom>(CloseRoute)
                .MapCommand<RejectRoom>(RejectRoute);
        }
    );

    [Test]
    [Arguments(CloseRoute)]
    [Arguments(ControllerCloseRoute)]
    public async Task Should_return_404_for_missing_stream(string route, CancellationToken cancellationToken)
        => await Assert.That(await Post(route, new CloseRoom(NewId()), cancellationToken)).IsEqualTo(HttpStatusCode.NotFound);

    [Test]
    public async Task Should_return_409_for_version_conflict(CancellationToken cancellationToken) {
        var cmd = new OpenRoom(NewId());

        await Assert.That(await Post(OpenRoute, cmd, cancellationToken)).IsEqualTo(HttpStatusCode.OK);
        await Assert.That(await Post(OpenRoute, cmd, cancellationToken)).IsEqualTo(HttpStatusCode.Conflict);
    }

    [Test]
    public async Task Should_return_400_for_domain_exception(CancellationToken cancellationToken)
        => await Assert.That(await Post(RejectRoute, new RejectRoom(NewId()), cancellationToken)).IsEqualTo(HttpStatusCode.BadRequest);

    static string NewId() => Guid.NewGuid().ToString("N");

    async Task<HttpStatusCode> Post<T>(string route, T command, CancellationToken cancellationToken) where T : class {
        using var client = _fixture.GetClient();

        var response = await client.ExecutePostAsync(new RestRequest(route).AddJsonBody(command), cancellationToken);

        return response.StatusCode;
    }
}
