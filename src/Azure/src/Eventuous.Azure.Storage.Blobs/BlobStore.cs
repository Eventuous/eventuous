// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Azure;
using Azure.Storage.Blobs.Models;

namespace Eventuous.Azure.Storage.Blobs;

/// <summary>
/// The result of reading a blob: its deserialized value, the current ETag, its metadata, and the
/// server time taken from the response, for clock-skew-free expiry checks.
/// </summary>
internal sealed record BlobReadResult<T>(T? Value, ETag ETag, IDictionary<string, string> Metadata, DateTimeOffset ServerTime);

/// <summary>
/// The result of reading blob properties without downloading content. <see cref="Exists"/> is false
/// when the blob is missing — the server time is still captured from the 404 response, so callers
/// can compute skew-free expiries for a blob they are about to create.
/// </summary>
internal sealed record BlobPropertiesResult(bool Exists, ETag ETag, IDictionary<string, string> Metadata, DateTimeOffset ServerTime);

/// <summary>
/// The result of a conditional write: whether it succeeded, the new ETag, and the server time from
/// the response. All default when the write lost the race.
/// </summary>
internal sealed record BlobWriteResult(bool Success, ETag ETag, DateTimeOffset ServerTime) {
    public static readonly BlobWriteResult Failed = new(false, default, default);
}

/// <summary>
/// ETag-based conditional blob operations over one container, shared by <see cref="BlobStorageProjector{T}"/>
/// and the lease store. Create-if-absent uses <c>IfNoneMatch = ETag.All</c>, update/delete use
/// <c>IfMatch</c>; 409/412 responses mean the conditional write lost the race.
/// </summary>
internal sealed class BlobStore(BlobContainerClient container) {
    public BlobContainerClient Container { get; } = container;

    /// <summary>
    /// Downloads and deserializes a blob. Returns null when the blob does not exist.
    /// </summary>
    public async Task<BlobReadResult<T>?> ReadAsync<T>(string blobName, JsonSerializerOptions jsonOptions, CancellationToken cancellationToken) {
        var blob = Container.GetBlobClient(blobName);

        try {
            var result = await blob.DownloadContentAsync(cancellationToken).NoContext();

            return new(
                result.Value.Content.ToObjectFromJson<T>(jsonOptions),
                result.Value.Details.ETag,
                result.Value.Details.Metadata,
                ServerTime(result.GetRawResponse())
            );
        } catch (RequestFailedException ex) when (IsNotFound(ex)) {
            return null;
        }
    }

    /// <summary>Reads blob properties (ETag, metadata, server time) without downloading content.</summary>
    public async Task<BlobPropertiesResult> ReadPropertiesAsync(string blobName, CancellationToken cancellationToken) {
        var blob = Container.GetBlobClient(blobName);

        try {
            var result = await blob.GetPropertiesAsync(cancellationToken: cancellationToken).NoContext();

            return new(true, result.Value.ETag, result.Value.Metadata, ServerTime(result.GetRawResponse()));
        } catch (RequestFailedException ex) when (IsNotFound(ex)) {
            return new(false, default, new Dictionary<string, string>(), ServerTime(ex.GetRawResponse()));
        }
    }

    /// <summary>
    /// Conditionally writes a blob: creates it when <paramref name="etag"/> is null (IfNoneMatch),
    /// otherwise updates it only if the ETag still matches (IfMatch). Returns the new ETag and the
    /// server time from the response on success.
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

            return new(true, response.Value.ETag, ServerTime(response.GetRawResponse()));
        } catch (RequestFailedException ex) when (IsConcurrencyConflict(ex)) {
            return BlobWriteResult.Failed;
        }
    }

    /// <summary>
    /// Conditionally updates only the metadata of a blob, if the ETag still matches. Returns the new ETag
    /// and the server time from the response on success.
    /// </summary>
    public async Task<BlobWriteResult> TryUpdateMetadataAsync(
            string                      blobName,
            IDictionary<string, string> metadata,
            ETag                        etag,
            CancellationToken           cancellationToken
        ) {
        var blob = Container.GetBlobClient(blobName);

        try {
            var response = await blob.SetMetadataAsync(metadata, new BlobRequestConditions { IfMatch = etag }, cancellationToken).NoContext();

            return new(true, response.Value.ETag, ServerTime(response.GetRawResponse()));
        } catch (RequestFailedException ex) when (IsConcurrencyConflict(ex) || IsNotFound(ex)) {
            return BlobWriteResult.Failed;
        }
    }

    /// <summary>
    /// Conditionally deletes a blob, if the ETag still matches. Returns false when the ETag no longer
    /// matches (someone else holds a newer version); a missing blob counts as already deleted.
    /// </summary>
    public async Task<bool> TryDeleteAsync(string blobName, ETag etag, CancellationToken cancellationToken) {
        var blob = Container.GetBlobClient(blobName);

        try {
            await blob.DeleteAsync(conditions: new BlobRequestConditions { IfMatch = etag }, cancellationToken: cancellationToken).NoContext();

            return true;
        } catch (RequestFailedException ex) when (IsNotFound(ex)) {
            return true;
        } catch (RequestFailedException ex) when (IsConcurrencyConflict(ex)) {
            return false;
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

    static DateTimeOffset ServerTime(Response? response) => response?.Headers.Date ?? DateTimeOffset.UtcNow;
}
