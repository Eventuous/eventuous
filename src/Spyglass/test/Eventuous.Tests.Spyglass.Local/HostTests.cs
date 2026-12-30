// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Net.Http.Json;
using Eventuous.Spyglass.Client;
using Eventuous.Spyglass.Components;
using Eventuous.Spyglass.Local;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Eventuous.Tests.Spyglass.Local;

public class HostTests {
    [Test]
    public async Task Accepts_only_local_hosts_by_default(CancellationToken cancellationToken) {
        await using var factory = new WebApplicationFactory<Dashboard>();
        using var client = factory.CreateClient();

        foreach (var host in new[] { "localhost", "127.0.0.1", "[::1]" }) {
            using var response = await client.GetAsync($"http://{host}:5177/", cancellationToken);
            await Assert.That(response.StatusCode).IsEqualTo(HttpStatusCode.OK);
        }

        using var foreign = await client.GetAsync("http://untrusted.example:5177/", cancellationToken);
        await Assert.That(foreign.StatusCode).IsEqualTo(HttpStatusCode.BadRequest);
    }

    [Test]
    public async Task Each_selection_retains_its_own_registry_and_key_after_switching_and_refreshing(CancellationToken cancellationToken) {
        var services = Read(new() {
            ["Spyglass:Services:0:Name"]   = "Bookings",
            ["Spyglass:Services:0:Url"]    = "http://localhost/bookings",
            ["Spyglass:Services:0:ApiKey"] = "first-key",
            ["Spyglass:Services:1:Name"]   = "Payments",
            ["Spyglass:Services:1:Url"]    = "http://localhost/payments",
        });

        var booking = Guid.NewGuid();
        var payment = Guid.NewGuid();
        var restart = Guid.NewGuid();
        var current = booking;
        var calls   = new List<(string Path, string? Key)>();

        using var http = new HttpClient(new Handler(request => {
            var path = request.RequestUri!.PathAndQuery;
            calls.Add((path, request.Headers.TryGetValues("X-Eventuous", out var keys) ? keys.Single() : null));

            return path switch {
                "/bookings/spyglass/ping" or "/payments/spyglass/ping" => Json("v1.0"),
                "/bookings/spyglass/aggregates" => Json(new[] { new SpyglassEntry(current, "BookingState", ["Pay"], ["Paid"], "Booking") }),
                "/payments/spyglass/aggregates" => Json(new[] { new SpyglassEntry(payment, "PaymentState", [], ["Recorded"]) }),
                _ => Json(new { state = new { amount = 150 }, events = new[] { new { eventType = "Recorded", payload = new { method = "card" } } } }),
            };
        }));

        var first  = await services[0].ConnectAsync(http, cancellationToken);
        var second = await services[1].ConnectAsync(http, cancellationToken);
        current = restart;
        var refreshed = await services[0].ConnectAsync(http, cancellationToken);

        await Assert.That(first.Registry.Single().Id).IsEqualTo(booking);
        await Assert.That(first.Registry.Single().AggregateType).IsEqualTo("Booking");
        await Assert.That(first.Registry.Single().Methods.Single()).IsEqualTo("Pay");
        await Assert.That(second.Registry.Single().AggregateType).IsNull();
        await Assert.That(second.Registry.Single().StateType).IsEqualTo("PaymentState");
        await Assert.That(refreshed.Registry.Single().Id).IsEqualTo(restart);

        var snapshot = await second.Load(second.Registry.Single().Id, "pay 42", 0, cancellationToken);
        await first.Load(first.Registry.Single().Id, "guest", -1, cancellationToken);
        await Assert.That(snapshot.State.GetProperty("amount").GetInt32()).IsEqualTo(150);
        await Assert.That(snapshot.Events.Single().EventType).IsEqualTo("Recorded");
        await Assert.That(snapshot.Events.Single().Payload.GetProperty("method").GetString()).IsEqualTo("card");

        await Assert.That(calls[^2].Path).IsEqualTo($"/payments/spyglass/load/{payment}/pay%2042?version=0");
        await Assert.That(calls[^1].Path).IsEqualTo($"/bookings/spyglass/load/{booking}/guest?version=-1");
        await Assert.That(calls.All(call => call.Key == (call.Path.StartsWith("/bookings/") ? "first-key" : null))).IsTrue();
    }

    [Test]
    [Arguments(HttpStatusCode.NotFound, "Refresh types")]
    [Arguments(HttpStatusCode.Unauthorized, "access key")]
    public async Task Reports_recovery_steps_when_a_discovered_service_changes(HttpStatusCode status, string hint, CancellationToken cancellationToken) {
        var service = new ServiceEndpoint("Bookings", new("http://localhost"), "private-key");
        var entry   = new SpyglassEntry(Guid.NewGuid(), "BookingState", [], [], "Booking");
        using var http = new HttpClient(new Handler(request => request.RequestUri!.AbsolutePath switch {
            "/spyglass/ping"       => Json("v1.0"),
            "/spyglass/aggregates" => Json(new[] { entry }),
            _                      => new(status) { Content = new StringContent("private response") },
        }));

        var session = await service.ConnectAsync(http, cancellationToken);
        var error   = await Assert.That(() => session.Load(entry.Id, "booking-42", -1, cancellationToken)!).Throws<InspectorLoadException>();

        await Assert.That(error!.Message).Contains(hint);
        await Assert.That(error.Message).DoesNotContain("private");
    }

    [Test]
    public async Task Renders_discovered_types_and_keeps_the_key_on_the_host() {
        var services = Read(new() {
            ["Spyglass:Services:0:Url"]    = "http://localhost:5051",
            ["Spyglass:Services:0:ApiKey"] = "private-key",
        });

        var html = await Render(services, request => {
            if (request.Headers.GetValues("X-Eventuous").Single() != "private-key") return new(HttpStatusCode.Unauthorized);

            return request.RequestUri!.AbsolutePath switch {
                "/spyglass/ping"       => Json("v1.0"),
                "/spyglass/aggregates" => Json(new[] { new SpyglassEntry(Guid.NewGuid(), "BookingState", ["BookRoom"], ["RoomBooked"], "Booking") }),
                _                      => throw new InvalidOperationException(),
            };
        });

        await Assert.That(html).Contains("localhost:5051");
        await Assert.That(html).Contains("Inspect Booking");
        await Assert.That(html).Contains("RoomBooked");
        await Assert.That(html).DoesNotContain("private-key");
    }

    [Test]
    public async Task Reports_protocol_mismatch_without_exposing_keys_or_service_responses() {
        var services = Read(new() {
            ["Spyglass:Services:0:Name"]   = "Bookings",
            ["Spyglass:Services:0:Url"]    = "http://localhost:5555",
            ["Spyglass:Services:0:ApiKey"] = "private-key",
            ["Spyglass:Services:1:Name"]   = "Payments",
            ["Spyglass:Services:1:Url"]    = "http://localhost:5556",
        });

        var html = await Render(services, _ => Json("v2.0-private-details"));
        await Assert.That(html).Contains("Bookings");
        await Assert.That(html).Contains("Payments");
        await Assert.That(html).Contains("Incompatible Spyglass protocol version. Expected v1.0.");
        await Assert.That(html).DoesNotContain("private");
    }

    [Test]
    public async Task Rejects_embedded_credentials_without_rendering_them() {
        var services = Read(new() { ["Spyglass:Services:0:Url"] = "http://user:private-key@localhost/" });
        var html     = await Render(services, _ => throw new InvalidOperationException());

        await Assert.That(html).Contains("Check the configured service URL");
        await Assert.That(html).DoesNotContain("private-key");
    }

    [Test]
    public async Task Shows_standalone_instructions_without_a_service() {
        var html = await Render(Read([]), _ => throw new InvalidOperationException());

        await Assert.That(html).Contains("eventuous-spyglass --service");
    }

    [Test]
    public async Task Transport_cannot_forward_keys_or_share_cookies() {
        using var handler = ServiceEndpoint.CreateHandler();
        await Assert.That(handler.AllowAutoRedirect).IsFalse();
        await Assert.That(handler.UseCookies).IsFalse();
    }

    static IReadOnlyList<ServiceEndpoint> Read(Dictionary<string, string?> settings)
        => ServiceEndpoint.Read(new ConfigurationBuilder().AddInMemoryCollection(settings).Build());

    static async Task<string> Render(IReadOnlyList<ServiceEndpoint> services, Func<HttpRequestMessage, HttpResponseMessage> respond) {
        using var http = new HttpClient(new Handler(respond));
        await using var provider = new ServiceCollection().AddSingleton(services).AddSingleton(http).BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, NullLoggerFactory.Instance);

        return await renderer.Dispatcher.InvokeAsync(async () => (await renderer.RenderComponentAsync<Dashboard>()).ToHtmlString());
    }

    static HttpResponseMessage Json(object data) => new(HttpStatusCode.OK) { Content = JsonContent.Create(data) };

    class Handler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(respond(request));
    }
}
