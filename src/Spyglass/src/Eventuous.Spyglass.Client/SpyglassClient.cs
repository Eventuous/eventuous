// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Net;
using System.Text.Json;

namespace Eventuous.Spyglass.Client;

/// <summary>Reads the Spyglass API of a single service.</summary>
[PublicAPI]
public sealed class SpyglassClient {
    static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web) {
        RespectNullableAnnotations           = true,
        RespectRequiredConstructorParameters = true
    };

    readonly HttpClient _httpClient;
    readonly Uri        _endpoint;
    readonly string?    _apiKey;

    /// <param name="httpClient">Caller-owned transport. Disable automatic redirects to keep the access key on the selected service.</param>
    /// <param name="baseUrl">Absolute service URL, including any path prefix before <c>/spyglass</c>.</param>
    /// <param name="apiKey">Optional access key sent in the <c>X-Eventuous</c> request header.</param>
    public SpyglassClient(HttpClient httpClient, Uri baseUrl, string? apiKey = null) {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(baseUrl);

        if (!baseUrl.IsAbsoluteUri || baseUrl.Scheme is not ("http" or "https") || baseUrl.UserInfo != "" || baseUrl.Query != "" || baseUrl.Fragment != "")
            throw new ArgumentException("Use an absolute HTTP or HTTPS service URL without credentials, query or fragment.", nameof(baseUrl));

        if (apiKey?.Any(char.IsControl) == true)
            throw new ArgumentException("The Spyglass access key contains an invalid header character.", nameof(apiKey));

        _httpClient = httpClient;
        _endpoint   = new($"{baseUrl.AbsoluteUri.TrimEnd('/')}/spyglass/");
        _apiKey     = apiKey;
    }

    /// <summary>Checks the service protocol and returns its version if supported.</summary>
    public async Task<string> PingAsync(CancellationToken cancellationToken = default) {
        var version = await GetAsync<string>("ping", cancellationToken).NoContext();
        if (version == "v1.0") return version;

        throw new SpyglassClientException(SpyglassError.IncompatibleVersion, "Incompatible Spyglass protocol version. Expected v1.0.");
    }

    /// <summary>Checks protocol compatibility and discovers the current service's registry. Refresh the IDs after a restart.</summary>
    public async Task<IReadOnlyList<SpyglassEntry>> GetAggregatesAsync(CancellationToken cancellationToken = default) {
        await PingAsync(cancellationToken).NoContext();

        var entries = await GetAsync<SpyglassEntry[]>("aggregates", cancellationToken).NoContext();

        foreach (var entry in entries) {
            if (entry is null || entry.Id == Guid.Empty || string.IsNullOrWhiteSpace(entry.StateType)
             || entry.Methods.Any(string.IsNullOrWhiteSpace) || entry.Events.Any(string.IsNullOrWhiteSpace))
                throw InvalidResponse();
        }

        return entries;
    }

    /// <summary>Loads a registry entry by its service-local ID and the entity ID, at a zero-based event index or -1 for latest.</summary>
    public async Task<SpyglassSnapshot> LoadAsync(Guid typeId, string entityId, int version = -1, CancellationToken cancellationToken = default) {
        ArgumentOutOfRangeException.ThrowIfLessThan(version, -1);
        ArgumentException.ThrowIfNullOrWhiteSpace(entityId);
        if (entityId is "." or "..") throw new ArgumentException("The entity ID cannot be a relative path segment.", nameof(entityId));

        var path     = FormattableString.Invariant($"load/{typeId:D}/{Uri.EscapeDataString(entityId)}?version={version}");
        var snapshot = await GetAsync<SpyglassSnapshot>(path, cancellationToken).NoContext();

        if (snapshot.State.ValueKind == JsonValueKind.Null || snapshot.Events.Any(e => string.IsNullOrWhiteSpace(e?.EventType)))
            throw InvalidResponse();

        return snapshot;
    }

    async Task<T> GetAsync<T>(string path, CancellationToken cancellationToken) {
        using var request = new HttpRequestMessage(HttpMethod.Get, new Uri(_endpoint, path));
        if (!string.IsNullOrEmpty(_apiKey)) request.Headers.Add("X-Eventuous", _apiKey);

        try {
            using var response = await _httpClient.SendAsync(request, cancellationToken).NoContext();
            if (!response.IsSuccessStatusCode) throw HttpError(response.StatusCode, path);

            var stream = await response.Content.ReadAsStreamAsync(cancellationToken).NoContext();

            return await JsonSerializer.DeserializeAsync<T>(stream, JsonOptions, cancellationToken).NoContext() ?? throw InvalidResponse();
        } catch (JsonException) {
            throw InvalidResponse();
        } catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) {
            throw new SpyglassClientException(SpyglassError.Unavailable, "The Spyglass request timed out.");
        } catch (HttpRequestException) {
            throw new SpyglassClientException(SpyglassError.Unavailable, "Could not reach the Spyglass service.");
        }
    }

    static SpyglassClientException InvalidResponse()
        => new(SpyglassError.InvalidResponse, "The service returned an invalid Spyglass response.");

    static SpyglassClientException HttpError(HttpStatusCode status, string path)
        => status switch {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                => new(SpyglassError.Unauthorized, "Spyglass access denied. Check the service access key.", status),
            HttpStatusCode.NotFound when path.StartsWith("load/", StringComparison.Ordinal)
                => new(SpyglassError.NotFound, "Registered type or stream not found. Refresh the registry and check the entity ID.", status),
            HttpStatusCode.NotFound
                => new(SpyglassError.NotFound, "Spyglass endpoint not found. Check the service URL.", status),
            HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests or >= HttpStatusCode.InternalServerError
                => new(SpyglassError.Unavailable, $"The Spyglass service is unavailable (HTTP {(int)status}).", status),
            _ => new(SpyglassError.InvalidResponse, $"Unexpected response from Spyglass (HTTP {(int)status}).", status)
        };
}
