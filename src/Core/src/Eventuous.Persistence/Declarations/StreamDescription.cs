// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

namespace Eventuous;

/// <summary>
/// Stream naming rule for one ID type in one store.
/// </summary>
abstract class StreamDescription(Type idType) {
    public Type IdType { get; } = idType;

    /// <summary>
    /// Checks if the legacy map has a rule for the same ID type.
    /// </summary>
    public abstract bool HasMapping(StreamNameMap map);
}

sealed class StreamDescription<TId>(Func<TId, StreamName> getName) : StreamDescription(typeof(TId)) where TId : Id {
    public StreamName GetName(TId id) => getName(id);

    public override bool HasMapping(StreamNameMap map) => map.HasMapping<TId>();
}
