// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Spyglass.Client;
using Eventuous.Spyglass.Components;
using Eventuous.Tools;

namespace Eventuous.Spyglass.Local;

sealed class ServiceEndpoint(string? name, Uri? url, string? apiKey) {
    public string Name { get; } = string.IsNullOrWhiteSpace(name) ? url?.Authority ?? "Unconfigured service" : name;

    public static IReadOnlyList<ServiceEndpoint> Read(IConfiguration configuration)
        => configuration.GetSection("Spyglass:Services").GetChildren()
            .Select(section => new ServiceEndpoint(
                    section["Name"],
                    Uri.TryCreate(section["Url"], UriKind.Absolute, out var uri) ? uri : null,
                    section["ApiKey"]
                )
            ).ToArray();

    public static SocketsHttpHandler CreateHandler()
        => new() {
            AllowAutoRedirect        = false,
            UseCookies               = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        };

    public async Task<InspectorSession> ConnectAsync(HttpClient http, CancellationToken cancellationToken) {
        ArgumentNullException.ThrowIfNull(url);
        var client   = new SpyglassClient(http, url, apiKey);
        var entries  = await client.GetAggregatesAsync(cancellationToken).NoContext();
        var registry = entries.Select(e => new InspectorType(e.Id, e.AggregateType, e.StateType, e.Methods, e.Events)).ToArray();

        return new(registry, LoadAsync);

        // Bind every load, including a pending comparison, to the service that supplied these IDs.
        async Task<InspectorSnapshot> LoadAsync(Guid typeId, string entityId, int version, CancellationToken token) {
            try {
                var snapshot = await client.LoadAsync(typeId, entityId, version, token).NoContext();

                return new(snapshot.State, snapshot.Events.Select(e => new InspectorEvent(e.EventType, e.Payload)).ToArray());
            } catch (SpyglassClientException e) {
                var message = e.Error == SpyglassError.NotFound
                    ? "Type or stream not found. Check the entity ID. If the service restarted, choose Refresh types."
                    : e.Message;

                throw new InspectorLoadException(message, e);
            }
        }
    }
}

sealed record InspectorSession(IReadOnlyList<InspectorType> Registry, InspectorLoad Load);
