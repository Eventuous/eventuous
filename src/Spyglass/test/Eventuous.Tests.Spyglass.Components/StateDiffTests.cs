// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Text.Json;
using Eventuous.Spyglass.Components;

namespace Eventuous.Tests.Spyglass.Components;

public class StateDiffTests {
    [Test]
    public async Task Ignores_property_order_and_equivalent_numbers() {
        var changes = Compare("""{"ids":[1,2],"price":100}""", """{ "price": 1e2, "ids": [1.0,2] }""");

        await Assert.That(changes).IsEmpty();
    }

    [Test]
    public async Task Distinguishes_missing_fields_from_json_null_in_both_directions() {
        var changes = Compare("""{"wasNull":null,"value":4}""", """{"nowNull":null,"value":null}""");
        var byPath  = changes.ToDictionary(c => c.Path);

        await Assert.That(changes.Count).IsEqualTo(3);
        await Assert.That(byPath["$.wasNull"].Before!.Value.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(byPath["$.wasNull"].After).IsNull();
        await Assert.That(byPath["$.nowNull"].Before).IsNull();
        await Assert.That(byPath["$.nowNull"].After!.Value.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(byPath["$.value"].Before!.Value.GetInt32()).IsEqualTo(4);
        await Assert.That(byPath["$.value"].After!.Value.ValueKind).IsEqualTo(JsonValueKind.Null);
    }

    [Test]
    public async Task Follows_nested_array_indices_and_preserves_added_and_removed_values() {
        var changes = Compare(
            """{"lines":[{"quantities":[1,2]},null],"ids":[]}""",
            """{"lines":[{"quantities":[1,3]}],"ids":[{"id":4}]}"""
        );

        await Assert.That(changes.Count).IsEqualTo(3);
        await Assert.That(changes[0].Path).IsEqualTo("$.lines[0].quantities[1]");
        await Assert.That(changes[0].Before!.Value.GetInt32()).IsEqualTo(2);
        await Assert.That(changes[0].After!.Value.GetInt32()).IsEqualTo(3);
        await Assert.That(changes[1].Path).IsEqualTo("$.lines[1]");
        await Assert.That(changes[1].After).IsNull();
        await Assert.That(changes[2].Path).IsEqualTo("$.ids[0]");
        await Assert.That(changes[2].Before).IsNull();
        await Assert.That(changes[2].After!.Value.GetProperty("id").GetInt32()).IsEqualTo(4);
    }

    [Test]
    public async Task Distinguishes_nested_paths_from_literal_keys() {
        var changes = Compare("""{"a.b":1,"a":{"b":2}}""", """{"a.b":2,"a":{"b":1}}""");

        await Assert.That(changes[0].Path).IsEqualTo("""$["a.b"]""");
        await Assert.That(changes[1].Path).IsEqualTo("$.a.b");
    }

    [Test]
    public async Task Replaces_the_root_when_its_kind_changes() {
        var change = Compare("null", "[]").Single();

        await Assert.That(change.Path).IsEqualTo("$");
        await Assert.That(change.Before!.Value.ValueKind).IsEqualTo(JsonValueKind.Null);
        await Assert.That(change.After!.Value.ValueKind).IsEqualTo(JsonValueKind.Array);
    }

    static IReadOnlyList<StateChange> Compare(string before, string after)
        => StateDiff.Compare(JsonElement.Parse(before), JsonElement.Parse(after));
}
