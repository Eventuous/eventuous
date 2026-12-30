// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;

namespace Eventuous.Spyglass.Components;

// An absent value is different from a present value whose JSON kind is Null.
record StateChange(string Path, JsonElement? Before, JsonElement? After);

static class StateDiff {
    public static IReadOnlyList<StateChange> Compare(JsonElement before, JsonElement after) {
        var changes = new List<StateChange>();
        Visit("$", before, after);

        return changes;

        void Visit(string path, JsonElement left, JsonElement right) {
            switch (left.ValueKind, right.ValueKind) {
                case (JsonValueKind.Object, JsonValueKind.Object):
                    var remaining = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                    foreach (var property in left.EnumerateObject()) {
                        remaining[property.Name] = property.Value;
                    }

                    foreach (var property in right.EnumerateObject()) {
                        var child = PropertyPath(path, property.Name);

                        if (remaining.Remove(property.Name, out var previous)) {
                            Visit(child, previous, property.Value);
                        }
                        else {
                            changes.Add(new(child, null, property.Value));
                        }
                    }

                    foreach (var (name, value) in remaining) {
                        changes.Add(new(PropertyPath(path, name), value, null));
                    }

                    break;
                case (JsonValueKind.Array, JsonValueKind.Array):
                    var oldItems = left.EnumerateArray();
                    var newItems = right.EnumerateArray();
                    var index    = 0;

                    while (oldItems.MoveNext()) {
                        var child = $"{path}[{index++}]";

                        if (newItems.MoveNext()) {
                            Visit(child, oldItems.Current, newItems.Current);
                        }
                        else {
                            changes.Add(new(child, oldItems.Current, null));
                        }
                    }

                    while (newItems.MoveNext()) {
                        changes.Add(new($"{path}[{index++}]", null, newItems.Current));
                    }

                    break;
                default:
                    if (!JsonElement.DeepEquals(left, right)) changes.Add(new(path, left, right));

                    break;
            }
        }
    }

    static string PropertyPath(string parent, string name)
        => name.Length > 0 && !char.IsAsciiDigit(name[0]) && name.All(c => char.IsAsciiLetterOrDigit(c) || c == '_')
            ? $"{parent}.{name}"
            : $"{parent}[{JsonSerializer.Serialize(name)}]";
}
