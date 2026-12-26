// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Runtime.InteropServices;

namespace Eventuous.Subscriptions.Checkpoints;

[PublicAPI]
[StructLayout(LayoutKind.Auto)]
public record struct Checkpoint(string Id, ulong? Position) {
    /// <summary>
    /// There is no checkpoint: the subscription has never stored where it started.
    /// </summary>
    public static Checkpoint Empty(string id) => new(id, null);

    /// <summary>
    /// The subscription started before the first event. Unlike <see cref="Empty"/>, it is a known place to start from,
    /// so the subscription must read from the very first event, regardless of its configured initial position.
    /// </summary>
    public static Checkpoint StartOfStream(string id) => new(id, null) { IsStartOfStream = true };

    /// <summary>
    /// True when the subscription started before the first event. There's no <see cref="Position"/> in this case, as
    /// zero can be the position of the first event.
    /// </summary>
    public bool IsStartOfStream { get; init; }

    /// <summary>
    /// True when there is no checkpoint, so the subscription must use its configured initial position.
    /// </summary>
    public readonly bool IsEmpty => Position == null && !IsStartOfStream;
}
