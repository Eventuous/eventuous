// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Tells generated snapshots from business events, using <see cref="MetaTags.Snapshot"/> in the event metadata
/// </summary>
static class SnapshotMark {
    public static NewStreamEvent CreateEvent(object stored) {
        var id = Guid.NewGuid();

        return new(id, stored, new() { [MetaTags.Snapshot] = id.ToString("D") });
    }

    // Compared as GUIDs, since stores return values from metadata as strings or JSON elements
    public static bool IsSnapshot(StreamEvent streamEvent)
        => streamEvent.Metadata?.GetString(MetaTags.Snapshot) is { } mark && Guid.TryParse(mark, out var id) && id == streamEvent.Id;

    /// <summary>
    /// Returns the event without the mark. The metadata is copied, as it belongs to the caller and can be used for several events.
    /// </summary>
    public static NewStreamEvent Remove(NewStreamEvent evt) {
        if (evt.Metadata?.ContainsKey(MetaTags.Snapshot) != true) return evt;

        var metadata = new Metadata(evt.Metadata);
        metadata.Remove(MetaTags.Snapshot);

        return evt with { Metadata = metadata };
    }
}
