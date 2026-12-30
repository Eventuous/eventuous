// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Net;

namespace Eventuous.Spyglass.Client;

[PublicAPI]
public enum SpyglassError {
    Unauthorized,
    NotFound,
    Unavailable,
    InvalidResponse,
    IncompatibleVersion
}

/// <summary>A Spyglass failure that can be reported without exposing request headers or response bodies.</summary>
[PublicAPI]
public sealed class SpyglassClientException(SpyglassError error, string message, HttpStatusCode? statusCode = null) : Exception(message) {
    public SpyglassError   Error      { get; } = error;
    public HttpStatusCode? StatusCode { get; } = statusCode;
}
