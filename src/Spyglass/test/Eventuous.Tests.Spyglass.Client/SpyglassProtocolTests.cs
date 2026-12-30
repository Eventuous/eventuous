// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Text.Json;
using Eventuous.Spyglass.Client;

namespace Eventuous.Tests.Spyglass.Client;

public class SpyglassProtocolTests {
    static readonly Uri Service = new("https://example.org/dev");

    [Test]
    [Arguments("https://example.org/dev?key=secret")]
    [Arguments("https://secret@example.org/")]
    [Arguments("https://example.org/dev#secret")]
    [Arguments("file:///tmp/local")]
    [Arguments("/dev")]
    public async Task Rejects_ambiguous_or_unsafe_service_urls(string url) {
        using var http = new HttpClient();
        var error = await Assert.That(() => new SpyglassClient(http, new(url, UriKind.RelativeOrAbsolute))).Throws<ArgumentException>();

        await Assert.That(error!.ToString()).DoesNotContain("secret");
    }

    [Test]
    public async Task Rejects_invalid_header_values_without_echoing_the_key() {
        using var http = new HttpClient();
        var error = await Assert.That(() => new SpyglassClient(http, Service, "secret\r\n")).Throws<ArgumentException>();

        await Assert.That(error!.ToString()).DoesNotContain("secret");
    }

    [Test]
    [Arguments("entity", -2)]
    [Arguments(" ", 0)]
    [Arguments("..", 0)]
    [Arguments(".", 0)]
    public async Task Rejects_invalid_load_arguments(string entityId, int version, CancellationToken cancellationToken) {
        using var http   = CreateHttpClient((_, _) => throw new InvalidOperationException());
        var       client = new SpyglassClient(http, Service);

        await Assert.That(() => client.LoadAsync(Guid.NewGuid(), entityId, version, cancellationToken)!).Throws<ArgumentException>();
    }

    [Test]
    public async Task Escapes_a_single_entity_segment_and_preserves_arbitrary_json(CancellationToken cancellationToken) {
        var typeId = Guid.NewGuid();

        using var http = CreateHttpClient(async (request, _) => {
            await Assert.That(request.RequestUri!.AbsoluteUri).IsEqualTo($"https://example.org/dev/spyglass/load/{typeId}/a%2Fb%3Fc%23d?version=-1");
            await Assert.That(request.Headers.GetValues("X-Eventuous").Single()).IsEqualTo("service-key");

            return await Json("""{"state":[1,2],"events":[{"eventType":"Test","payload":null}]}""");
        });

        var client = new SpyglassClient(http, Service, "service-key");
        var result = await client.LoadAsync(typeId, "a/b?c#d", cancellationToken: cancellationToken);

        await Assert.That(result.State[1].GetInt32()).IsEqualTo(2);
        await Assert.That(result.Events[0].Payload.ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    [Arguments("not JSON")]
    [Arguments("null")]
    [Arguments("""{"events":[]}""")]
    [Arguments("""{"state":{},"events":null}""")]
    [Arguments("""{"state":{},"events":[null]}""")]
    [Arguments("""{"state":{},"events":[{"eventType":"MissingPayload"}]}""")]
    [Arguments("""{"state":{},"events":[{"eventType":"","payload":1}]}""")]
    public async Task Rejects_invalid_snapshots(string body, CancellationToken cancellationToken) {
        using var http   = CreateHttpClient((_, _) => Json(body));
        var       client = new SpyglassClient(http, Service);

        var error = await Assert.That(() => client.LoadAsync(Guid.NewGuid(), "id", -1, cancellationToken)!).Throws<SpyglassClientException>();

        await Assert.That(error!.Error).IsEqualTo(SpyglassError.InvalidResponse);
    }

    [Test]
    [Arguments("[null]")]
    [Arguments("[{}]")]
    [Arguments("""[{"id":"00000000-0000-0000-0000-000000000000","stateType":"State","aggregateType":null,"methods":[],"events":[]}]""")]
    [Arguments("""[{"id":"ea7d2a23-e1b8-41ea-bcad-9186b325ef78","stateType":"State","aggregateType":null,"methods":[],"events":[null]}]""")]
    public async Task Rejects_incomplete_registry_entries(string body, CancellationToken cancellationToken) {
        using var http   = CreateHttpClient((request, _) => Json(request.RequestUri!.AbsolutePath.EndsWith("/ping", StringComparison.Ordinal) ? "\"v1.0\"" : body));
        var       client = new SpyglassClient(http, Service);

        var error = await Assert.That(() => client.GetAggregatesAsync(cancellationToken)!).Throws<SpyglassClientException>();

        await Assert.That(error!.Error).IsEqualTo(SpyglassError.InvalidResponse);
    }

    [Test]
    [Arguments(HttpStatusCode.Forbidden, SpyglassError.Unauthorized)]
    [Arguments(HttpStatusCode.ServiceUnavailable, SpyglassError.Unavailable)]
    [Arguments(HttpStatusCode.BadRequest, SpyglassError.InvalidResponse)]
    public async Task Reports_http_failure_without_disclosing_server_content(HttpStatusCode status, SpyglassError expected, CancellationToken cancellationToken) {
        using var http   = CreateHttpClient((_, _) => Task.FromResult(new HttpResponseMessage(status) { ReasonPhrase = "secret", Content = new StringContent("secret") }));
        var       client = new SpyglassClient(http, Service, "secret");

        var error = await Assert.That(() => client.PingAsync(cancellationToken)!).Throws<SpyglassClientException>();

        await Assert.That(error!.Error).IsEqualTo(expected);
        await Assert.That(error.StatusCode).IsEqualTo(status);
        await Assert.That(error.ToString()).DoesNotContain("secret");
    }

    [Test]
    [Arguments(true)]
    [Arguments(false)]
    public async Task Reports_transport_failure_as_unavailable(bool timedOut, CancellationToken cancellationToken) {
        Exception failure = timedOut ? new TaskCanceledException("secret") : new HttpRequestException("secret");
        using var http    = CreateHttpClient((_, _) => throw failure);
        var       client  = new SpyglassClient(http, Service, "secret");

        var error = await Assert.That(() => client.PingAsync(cancellationToken)!).Throws<SpyglassClientException>();

        await Assert.That(error!.Error).IsEqualTo(SpyglassError.Unavailable);
        await Assert.That(error.ToString()).DoesNotContain("secret");
    }

    [Test]
    public async Task Preserves_caller_cancellation_during_a_load() {
        using var source = new CancellationTokenSource();
        using var http   = CreateHttpClient((_, token) => {
            source.Cancel();
            token.ThrowIfCancellationRequested();

            return Task.FromResult(new HttpResponseMessage());
        });

        var client = new SpyglassClient(http, Service);

        await Assert.That(() => client.LoadAsync(Guid.NewGuid(), "id", 0, source.Token)!).Throws<OperationCanceledException>();
    }

    static Task<HttpResponseMessage> Json(string body)
        => Task.FromResult(new HttpResponseMessage { Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json") });

    static HttpClient CreateHttpClient(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) => new(new Handler(send));

    sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => send(request, cancellationToken);
    }
}
