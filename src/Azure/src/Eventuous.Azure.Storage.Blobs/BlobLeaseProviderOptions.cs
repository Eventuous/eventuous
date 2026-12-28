// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Azure.Storage.Blobs;

/// <summary>
/// Options for <see cref="BlobLeaseProvider"/>.
/// </summary>
public class BlobLeaseProviderOptions {
    /// <summary>
    /// The blob container holding the lease blobs. The container must exist; the provider doesn't create it.
    /// Default is <c>eventuous-leases</c>.
    /// </summary>
    public string ContainerName { get; set; } = "eventuous-leases";

    /// <summary>
    /// Optional prefix for lease blob names. Default is empty, so the blob name is the lease id.
    /// </summary>
    public string BlobPrefix { get; set; } = "";
}
