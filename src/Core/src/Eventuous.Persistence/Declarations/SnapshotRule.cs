// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Frozen;

namespace Eventuous;

/// <summary>
/// Rule to create snapshots of a state
/// </summary>
/// <param name="EventType">Domain type of the snapshot</param>
/// <param name="Every">Number of business events since the replay point that makes a snapshot due</param>
/// <param name="OrAfter">Business events that make a snapshot due by themselves</param>
/// <param name="Create">Function that creates the snapshot from the final state</param>
sealed record SnapshotRule(Type EventType, int Every, FrozenSet<Type> OrAfter, Func<object, object?> Create);
