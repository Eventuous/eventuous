// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

public static class MetaTags {
    const string Prefix = "eventuous";

    public const string MessageId     = $"{Prefix}.message-id";
    public const string CorrelationId = $"{Prefix}.correlation-id";
    public const string CausationId   = $"{Prefix}.causation-id";

    /// <summary>
    /// Marks a generated state snapshot. The value is the ID of the event itself, so the mark isn't valid when copied to another event.
    /// </summary>
    public const string Snapshot = $"{Prefix}.snapshot";
}
