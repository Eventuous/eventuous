// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Runtime.CompilerServices;
using Eventuous.Shared.Generators;
using static Eventuous.Tests.Shared.Analyzers.AnalyzerRunner;

namespace Eventuous.Tests.Shared.Analyzers;

public class Analyzer_Ev001_Tests {
    [Test]
    public async Task Should_warn_for_unannotated_events_in_state_and_aggregate() {
        // Load the actual source from Analyzed.cs so the test reflects real code
        var source = LoadAnalyzedSource();

        var compilation = CreateCompilation(source);

        var diagnostics = await GetAnalyzerDiagnostics(compilation);

        // We expect at least three EV001 diagnostics:
        // - State<TestState>.On<Events.RoomBooked>(...)
        // - Aggregate.Apply(new Events.RoomBooked(...))
        // - EventHandler.On<Events.RoomBooked>(...)
        var ev001 = diagnostics.Where(d => d.Id == EventUsageAnalyzer.DiagnosticId).ToArray();

        await Assert.That(ev001.Length).IsGreaterThanOrEqualTo(3);

        // Optional: verify diagnostic messages mention the event type name
        await Assert.That(ev001.Any(d => d.GetMessage().Contains("RoomBooked"))).IsTrue();
    }

    [Test]
    public async Task Should_not_warn_for_object_typed_payload_passed_to_when() {
        // Issue #535: replaying deserialized payloads (statically typed as object) through
        // State<T>.When() must not produce a false positive for 'object'
        var source = LoadAnalyzedSource();

        var compilation = CreateCompilation(source);

        var diagnostics = await GetAnalyzerDiagnostics(compilation);

        var objectDiagnostics = diagnostics.Where(d => d.GetMessage().Contains("'object'")).ToArray();

        await Assert.That(objectDiagnostics.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Should_warn_for_unannotated_event_created_in_functional_act() {
        // Pins the functional-service Act/ActAsync path: if the builder type lookups go stale,
        // this diagnostic disappears and the test fails
        var source = LoadAnalyzedSource();

        var compilation = CreateCompilation(source);

        var diagnostics = await GetAnalyzerDiagnostics(compilation);

        await Assert.That(diagnostics.Any(d => d.GetMessage().Contains("BookingCancelled"))).IsTrue();
    }

    [Test]
    public async Task Should_not_warn_for_event_registered_via_type_map() {
        // Pins the TypeMapper.AddType suppression: if the TypeMapper lookup goes stale,
        // an unexpected diagnostic appears and the test fails
        var source = LoadAnalyzedSource();

        var compilation = CreateCompilation(source);

        var diagnostics = await GetAnalyzerDiagnostics(compilation);

        await Assert.That(diagnostics.Any(d => d.GetMessage().Contains("RoomRegistered"))).IsFalse();
    }

    [Test]
    public async Task Should_not_warn_for_helper_allocations_in_act_handlers() {
        // Infrastructure allocations inside Act handlers (e.g. List<object>) are not domain events
        var source = LoadAnalyzedSource();

        var compilation = CreateCompilation(source);

        var diagnostics = await GetAnalyzerDiagnostics(compilation);

        await Assert.That(diagnostics.Any(d => d.GetMessage().Contains("List"))).IsFalse();
    }

    [Test]
    public async Task Should_report_sync_act_event_exactly_once() {
        // The Act invocation traversal and the object-creation safety net must not both report the same creation
        var source = LoadAnalyzedSource();

        var compilation = CreateCompilation(source);

        var diagnostics = await GetAnalyzerDiagnostics(compilation);

        await Assert.That(diagnostics.Count(d => d.GetMessage().Contains("TableBooked"))).IsEqualTo(1);
    }

    [Test]
    [Arguments("new object[] { new Deposited(new Money(5)) }")]
    [Arguments("new object[] { new Deposited(new Money(5)) { Fee = new Money(1) } }")]
    [Arguments("new object[] { new Deposited(new Money(5)) { Notes = new List<Note> { new Note(new Money(1)) } } }")]
    [Arguments("new List<object> { new Deposited(new Money(5)) }")]
    public async Task Should_warn_only_for_event_that_contains_value_objects(string events) {
        var expected = events[events.IndexOf("new Deposited", StringComparison.Ordinal)..^2];

        await AssertFindings([CreateService($"_ => {events}")], new Finding(EventUsageAnalyzer.DiagnosticId, "Deposited", expected));
        await AssertFindings([CreateService("Handle", $"return {events};")], new Finding(EventUsageAnalyzer.DiagnosticId, "Deposited", expected));
    }

    [Test]
    [Arguments("var price = new Money(5); return new object[] { new Deposited(price) };", "new Deposited(price)")]
    [Arguments("var price = new Money(5); return new object[] { new Deposited(default) { Fee = price } };", "new Deposited(default) { Fee = price }")]
    [Arguments("var price = cmd.Amount > 5 ? new Money(0) : new Money(5); return new object[] { new Deposited(price) };", "new Deposited(price)")]
    [Arguments("var price = cmd.Amount switch { 0 => new Money(0), _ => new Money(5) }; return new object[] { new Deposited(price) };", "new Deposited(price)")]
    [Arguments("var price = new Money(5); var same = price; return new object[] { new Deposited(same) };", "new Deposited(same)")]
    [Arguments("var notes = new List<Note> { new Note(new Money(1)) }; return new object[] { new Deposited(default) { Notes = notes } };", "new Deposited(default) { Notes = notes }")]
    [Arguments("List<Note> notes = [new Note(new Money(1))]; return new object[] { new Deposited(default) { Notes = notes } };", "new Deposited(default) { Notes = notes }")]
    [Arguments("var batch = new EventBatch { new Deposited(new Money(5)) }; Console.WriteLine((object)batch); return batch;", "new Deposited(new Money(5))")]
    [Arguments("var batch = new EventBatch { new Deposited(new Money(5)) }; Console.WriteLine(\"{0} {1} {2} {3}\", batch, 1, 2, 3); return batch;", "new Deposited(new Money(5))")]
    [Arguments("var notes = new List<Note>(); for (var i = 0; i < 2; i++) notes.Add(new Note(new Money(1))); return new object[] { new Deposited(default) { Notes = notes } };", "new Deposited(default) { Notes = notes }")]
    [Arguments("var notes = new List<Note>(); notes.AddRange([new Note(new Money(1))]); if (notes.Count == 0) return []; return new object[] { new Deposited(default) { Notes = notes } };", "new Deposited(default) { Notes = notes }")]
    [Arguments("var notes = new List<Note>(); notes.AddRange([new Note(new Money(1))]); if (!notes.Any()) return []; return new object[] { new Deposited(default) { Notes = notes } };", "new Deposited(default) { Notes = notes }")]
    [Arguments("var notes = new List<Note>(); notes.Add(new Note(new Money(1))); return new object[] { new Deposited(new(notes.Count)) };", "new Deposited(new(notes.Count))")]
    [Arguments("var note = new Note(new Money(5)); return new object[] { new Deposited(note.Price) };", "new Deposited(note.Price)")]
    [Arguments("var note = new Note(new Money(cmd.Amount)); if (note.Price.Value <= 0) return []; return new object[] { new Deposited(note.Price) };", "new Deposited(note.Price)")]
    [Arguments("var notes = new List<Note>(); notes.Add(new Note(new Money(1))); if (!notes.Any()) return []; return new object[] { new Deposited(new(notes.Count)) };", "new Deposited(new(notes.Count))")]
    [Arguments("var events = new Dictionary<int, object>(); events[0] = new Deposited(new Money(5)); return events.Values;", "new Deposited(new Money(5))")]
    [Arguments("var details = new Details(new()); if (details.Notes.Count == 0 || !details.Notes.Any()) return []; return new object[] { new Deposited(default) { Details = details } };", "new Deposited(default) { Details = details }")]
    [Arguments("var details = new Details(new()); if (details.Notes?.Any() != true || details.Notes is not { Count: > 0 }) return []; return new object[] { new Deposited(default) { Details = details } };", "new Deposited(default) { Details = details }")]
    [Arguments("var details = new Details(new()); foreach (var x in details.Notes) Console.WriteLine(x); return new object[] { new Deposited(default) { Details = details } };", "new Deposited(default) { Details = details }")]
    [Arguments("var notes = new List<Note> { new Note(new Money(1)) }; if (notes?.Any() != true || notes is not { Count: > 0 } || notes == null) return []; return new object[] { new Deposited(default) { Notes = notes } };", "new Deposited(default) { Notes = notes }")]
    [Arguments("var items = new Note[1]; items[0] = new Note(new Money(1)); var notes = new List<Note>(items); return new object[] { new Deposited(default) { Notes = notes } };", "new Deposited(default) { Notes = notes }")]
    [Arguments("var events = new List<object>(); events.Add(new Deposited(new Money(5))); return events;", "new Deposited(new Money(5))")]
    [Arguments("var events = new object[1]; events[0] = new Deposited(new Money(5)); return events;", "new Deposited(new Money(5))")]
    [Arguments("EventBatch batch = new Dictionary<int, EventBatch>().TryGetValue(1, out batch) ? batch : new EventBatch { new Deposited(new Money(5)) }; return batch;", "new Deposited(new Money(5))")]
    [Arguments("var deposited = new Deposited(new Money(5)); return new object[] { deposited };", "new Deposited(new Money(5))")]
    [Arguments("return new EventBatch { new Deposited(new Money(5)) };", "new Deposited(new Money(5))")]
    [Arguments("var batch = new EventBatch { new Deposited(new Money(5)) }; return batch;", "new Deposited(new Money(5))")]
    public async Task Should_warn_only_for_event_when_values_and_collections_are_separate(string body, string expected) {
        const string batch = "public class EventBatch : System.Collections.Generic.List<object>;";

        var finding = new Finding(EventUsageAnalyzer.DiagnosticId, "Deposited", expected);

        await AssertFindings([CreateService($"cmd => {{ {body} }}"), batch], finding);
        await AssertFindings([CreateService("Handle", body), batch], finding);
    }

    [Test]
    [Arguments("return new object[] { new NotesAdded { new Note(new Money(1)) } };")]
    [Arguments("return new[] { new NotesAdded { new Note(new Money(1)) } };")]
    [Arguments("List<object> events = [new NotesAdded { new Note(new Money(1)) }]; return events;")]
    [Arguments("return new List<object> { new NotesAdded { new Note(new Money(1)) } };")]
    [Arguments("var added = new NotesAdded { new Note(new Money(1)) }; return new object[] { added };")]
    [Arguments("var notes = new List<object>(); notes.Add(new NotesAdded { new Note(new Money(1)) }); return notes;")]
    [Arguments("var events = new object[1]; events[0] = new NotesAdded { new Note(new Money(1)) }; return events;")]
    [Arguments("var events = new List<object> { 1 }; events[0] = new NotesAdded { new Note(new Money(1)) }; return events;")]
    public async Task Should_warn_for_collection_used_as_event(string body) {
        const string type = "public class NotesAdded : System.Collections.Generic.List<Note>;";

        var finding = new Finding(EventUsageAnalyzer.DiagnosticId, "NotesAdded", "new NotesAdded { new Note(new Money(1)) }");

        await AssertFindings([CreateService($"_ => {{ {body} }}"), type], finding);
        await AssertFindings([CreateService("Handle", body), type], finding);
    }

    [Test]
    public async Task Should_warn_only_for_collection_event_filled_separately() {
        const string body = "var added = new NotesAdded(); added.Add(new Note(new Money(1))); return new object[] { added };";
        const string type = "public class NotesAdded : System.Collections.Generic.List<Note>;";

        var finding = new Finding(EventUsageAnalyzer.DiagnosticId, "NotesAdded", "new NotesAdded()");

        await AssertFindings([CreateService($"_ => {{ {body} }}"), type], finding);
        await AssertFindings([CreateService("Handle", body), type], finding);
    }

    [Test]
    public async Task Should_warn_for_value_that_is_also_returned() {
        const string body = "{ var price = new Money(5); return new object[] { new Deposited(price), price }; }";

        await AssertFindings(
            [CreateService($"_ => {body}")],
            new Finding(EventUsageAnalyzer.DiagnosticId, "Money", "new Money(5)"),
            new Finding(EventUsageAnalyzer.DiagnosticId, "Deposited", "new Deposited(price)")
        );
    }

    [Test]
    public async Task Should_warn_for_event_created_by_function_passed_to_another_creation() {
        const string events = "new object[] { new Lazy(() => new object[] { new Deposited(default) }) }";

        Finding[] expected = [
            new(EventUsageAnalyzer.DiagnosticId, "Lazy", "new Lazy(() => new object[] { new Deposited(default) })"),
            new(EventUsageAnalyzer.DiagnosticId, "Deposited", "new Deposited(default)"),
        ];

        await AssertFindings([CreateService($"_ => {events}")], expected);
        await AssertFindings([CreateService("Handle", $"return {events};")], expected);
    }

    [Test]
    public async Task Should_stay_silent_when_event_type_attribute_cannot_be_resolved() {
        // Without the assembly defining [EventType] and TypeMapper, neither annotations nor explicit
        // registrations can be checked — the analyzer must stay silent rather than risk false positives
        var source = LoadAnalyzedSource();

        var compilation = CreateCompilation(source, includeSharedAssembly: false);

        var diagnostics = await GetAnalyzerDiagnostics(compilation, allowCompilationErrors: true);

        await Assert.That(diagnostics.Length).IsEqualTo(0);
    }

    [Test]
    public async Task Should_resolve_all_well_known_type_names() {
        // Every metadata name the analyzer relies on must resolve against the current assemblies;
        // a type rename that misses the analyzer fails here
        var compilation = CreateCompilation("// intentionally empty");

        var unresolved = WellKnownTypeNames.All.Where(name => compilation.GetTypeByMetadataName(name) == null).ToArray();

        await Assert.That(unresolved).IsEmpty();
    }

    // The handler is a lambda, or the name of the local function that has the given body
    static string CreateService(string handler, string body = "return new object[0];")
        => $$"""
             using System;
             using System.Collections.Generic;
             using System.Linq;
             using Eventuous;

             public readonly record struct Money(decimal Value);
             public record Note(Money Price);
             public record Deposited(Money Amount) { public Money Fee { get; init; } public List<Note> Notes { get; init; } public Details Details { get; init; } }
             public record Details(List<Note> Notes);
             public record Lazy(Func<object[]> Create);
             public record Deposit(decimal Amount);
             public record AccountState : State<AccountState>;

             public class AccountService : CommandService<AccountState> {
                 public AccountService(IEventStore store) : base(store) {
                     On<Deposit>().InState(ExpectedState.New).GetStream(_ => new StreamName("Account-42")).Act({{handler}});

                     static IEnumerable<object> Handle(Deposit cmd) { {{body}} }
                 }
             }
             """;

    static string LoadAnalyzedSource([CallerFilePath] string? caller = null) {
        var dir = Path.GetDirectoryName(caller!)!;
        var path = Path.Combine(dir, "Analyzed.cs");
        return File.ReadAllText(path);
    }
}
