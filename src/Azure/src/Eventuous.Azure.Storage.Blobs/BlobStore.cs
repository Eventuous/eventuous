// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Azure;
using Azure.Storage.Blobs.Models;

namespace Eventuous.Azure.Storage.Blobs;

/// <summary>
/// The result of reading a blob: its raw content, the current ETag, its metadata, and the
/// server time taken from the response, for clock-skew-free expiry checks. Content is left
/// undeserialised so callers can inspect metadata (e.g. idempotency markers) before committing
/// to deserialisation.
/// </summary>
internal sealed record BlobReadResult(BinaryData Content, ETag ETag, IDictionary<string, string> Metadata, DateTimeOffset ServerTime);

/// <summary>
/// The result of a conditional write: whether it succeeded and the new ETag. All default when the
/// write lost the race. Deliberately carries no server time — a write completes after any read, so
/// its response timestamp must not be used to compute expiries that were stored in the same request.
/// </summary>
internal sealed record BlobWriteResult(bool Success, ETag ETag) {
    public static readonly BlobWriteResult Failed = new(false, default);
}

/// <summary>
/// ETag-based conditional blob operations over one container, used by <see cref="BlobStorageProjector{T}"/>.
/// Create-if-absent uses <c>IfNoneMatch = ETag.All</c>, updates use <c>IfMatch</c>; 409/412 responses
/// mean the conditional write lost the race. The static error-classification and server-time helpers
/// are shared with <see cref="BlobLeaseProvider"/>.
/// </summary>
internal sealed class BlobStore(BlobContainerClient container) {
    public BlobContainerClient Container { get; } = container;

    /// <summary>
    /// Downloads a blob without deserialising its content. Returns null when the blob does not exist.
    /// </summary>
    public async Task<BlobReadResult?> ReadAsync(string blobName, CancellationToken cancellationToken) {
        var blob = Container.GetBlobClient(blobName);

        try {
            var result = await blob.DownloadContentAsync(cancellationToken).NoContext();

            return new(
                result.Value.Content,
                result.Value.Details.ETag,
                result.Value.Details.Metadata,
                ServerTime(result.GetRawResponse())
            );
        } catch (RequestFailedException ex) when (IsNotFound(ex)) {
            return null;
        }
    }

    /// <summary>
    /// Conditionally writes a blob: creates it when <paramref name="etag"/> is null (IfNoneMatch),
    /// otherwise updates it only if the ETag still matches (IfMatch). Returns the new ETag on success.
    /// </summary>
    public async Task<BlobWriteResult> TryWriteAsync(
            string                     blobName,
            byte[]                     content,
            IDictionary<string, string> metadata,
            ETag?                      etag,
            CancellationToken          cancellationToken
        ) {
        var blob       = Container.GetBlobClient(blobName);
        var conditions = etag == null
            ? new BlobRequestConditions { IfNoneMatch = ETag.All }
            : new BlobRequestConditions { IfMatch = etag.Value };

        try {
            using var stream = new MemoryStream(content);
            var response = await blob.UploadAsync(stream, BuildUploadOptions(conditions, metadata), cancellationToken).NoContext();

            return new(true, response.Value.ETag);
        } catch (RequestFailedException ex) when (IsConcurrencyConflict(ex)) {
            return BlobWriteResult.Failed;
        }
    }

    public static bool IsConcurrencyConflict(RequestFailedException ex)
        => ex.Status is 412 or 409 &&
            (ex.ErrorCode == BlobErrorCode.ConditionNotMet.ToString() || ex.ErrorCode == BlobErrorCode.BlobAlreadyExists.ToString());

    public static bool IsNotFound(RequestFailedException ex)
        => ex.Status == 404 && ex.ErrorCode == BlobErrorCode.BlobNotFound.ToString();

    /// <summary>
    /// Azure requires metadata values to be ASCII, so arbitrary strings are stored percent-encoded.
    /// </summary>
    public static string EncodeMetadata(string value) => Uri.EscapeDataString(value);

    public static BlobUploadOptions BuildUploadOptions(BlobRequestConditions conditions, IDictionary<string, string> metadata)
        => new() {
            Conditions  = conditions,
            HttpHeaders = new BlobHttpHeaders { ContentType = "application/json" },
            Metadata    = metadata
        };

    internal static DateTimeOffset ServerTime(Response? response) => response?.Headers.Date ?? DateTimeOffset.UtcNow;
}
