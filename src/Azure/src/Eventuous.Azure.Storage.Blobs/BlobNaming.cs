// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous.Azure.Storage.Blobs;

/// <summary>
/// The default blob naming convention, as a single source of truth for writers and readers.
/// <see cref="BlobStorageProjector{T}"/> writes with this convention; readers should compute
/// blob names through this API instead of hardcoding the format.
/// </summary>
[PublicAPI]
public static class BlobNaming {
    /// <summary>
    /// The default blob name for a state object: <c>{id}/{StateType}.json</c>.
    /// </summary>
    public static string Default(string id, Type stateType) => $"{id}/{stateType.Name}.json";

    /// <summary>
    /// The default blob name for a state object of type <typeparamref name="T"/>.
    /// </summary>
    public static string Default<T>(string id) => Default(id, typeof(T));
}
