// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Aspire.Hosting.ApplicationModel;

namespace Eventuous.Spyglass.Aspire;

/// <summary>The Spyglass Local process in the Aspire dashboard.</summary>
[PublicAPI]
public sealed class SpyglassResource : ExecutableResource {
    internal SpyglassResource(string name, string command, string workingDirectory) : base(name, command, workingDirectory) { }

    internal int ServiceCount { get; set; }
}
