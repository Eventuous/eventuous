// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Shared.Generators;
using Microsoft.CodeAnalysis;
using static Eventuous.Tests.Shared.Analyzers.AnalyzerRunner;

namespace Eventuous.Tests.Shared.Analyzers;

public class Analyzer_StreamHelper_Tests {
    const string StreamHelper = "EVTC003";

    const string Domain = """
                          using System;
                          using System.Linq;
                          using System.Threading.Tasks;
                          using Eventuous;

                          public record AccountId(string Value) : Id(Value);
                          public record AccountState : State<AccountState>;
                          public record OtherState : State<OtherState>;
                          public record Deposit(string AccountId);
                          """;

    const string DeclareAccount = "stream => stream.For<AccountState>()";
    const string DeclareOther   = "stream => stream.For<OtherState>()";

    const string HelperCall = "GetStream(cmd.AccountId)";

    static readonly Finding Account = new(StreamHelper, "AccountState", HelperCall);

    [Test]
    public async Task Should_warn_once_when_state_is_declared_in_another_file()
        => await AssertFindings([Service($".GetStream(cmd => {HelperCall})"), Stream(DeclareAccount)], Account);

    [Test]
    public async Task Should_warn_when_state_is_declared_with_rules()
        => await AssertFindings([Service($".GetStream(cmd => {HelperCall})"), Stream("stream => { stream.For<AccountState>(state => { }); }")], Account);

    [Test]
    public async Task Should_find_declaration_in_file_before_the_call()
        => await AssertFindings([Domain + StreamClass(DeclareAccount), ServiceClass($".GetStream(cmd => {HelperCall})", "Eventuous.")], Account);

    [Test]
    public async Task Should_suggest_get_id() {
        var compilation = CreateCompilation([("0.cs", Service($".GetStream(cmd => {HelperCall})")), ("1.cs", Stream(DeclareAccount))]);
        var diagnostics = await GetAnalyzerDiagnostics(compilation);

        await Assert.That(diagnostics.Single().GetMessage())
            .IsEqualTo("'AccountState' is declared in a stream, but this helper names the stream after the state type; use .GetId(...) in the command handler to get the declared name");
    }

    [Test]
    [Arguments(""".GetStream(_ => new StreamName("Legacy-42"))""")]
    [Arguments(""".GetStream(cmd => new($"Legacy-{cmd.AccountId}"))""")]
    [Arguments(""".GetStream(cmd => StreamName.ForState<AccountState>(cmd.AccountId))""")]
    [Arguments(".GetId(cmd => new AccountId(cmd.AccountId))")]
    // The helper is only a part of a deliberate name, which GetId cannot replace
    [Arguments($$""".GetStream(cmd => new StreamName({{HelperCall}} + "-archive"))""")]
    [Arguments($$""".GetStream(cmd => new($"{{{HelperCall}}}-archive"))""")]
    public async Task Should_not_warn_for_other_ways_to_get_stream(string getStream)
        => await AssertFindings([Service(getStream), Stream(DeclareAccount)]);

    [Test]
    public async Task Should_not_warn_for_another_state()
        => await AssertFindings([Service($".GetStream(cmd => {HelperCall})"), Stream(DeclareOther)]);

    [Test]
    public async Task Should_not_warn_without_declaration()
        => await AssertFindings([Service($".GetStream(cmd => {HelperCall})")]);

    [Test]
    public async Task Should_not_warn_for_state_that_keeps_stream_names()
        => await AssertFindings(
            [
                Service($".GetStream(cmd => {HelperCall})"),
                "public static class Persistence { public static void Declare(Eventuous.LogicalStoreBuilder store, Eventuous.EventMap map) => store.State<AccountState>(map); }",
            ]
        );

    [Test]
    [Arguments("stream => { stream.For<OtherState>().For<AccountState>(); }")]
    [Arguments("stream => { if (DateTime.Now.Year > 2000) stream.For<AccountState>(); }")]
    public async Task Should_find_declaration_anywhere_in_stream(string configure)
        => await AssertFindings([Service($".GetStream(cmd => {HelperCall})"), Stream(configure)], Account);

    [Test]
    public async Task Should_find_declaration_outside_of_stream_call()
        => await AssertFindings(
            [
                Service($".GetStream(cmd => {HelperCall})"),
                "public static class Persistence { public static void Declare(Eventuous.StreamBuilder<AccountId> stream) => stream.For<AccountState>(); }",
            ],
            Account
        );

    [Test]
    public async Task Should_warn_in_async_handler()
        => await AssertFindings([Service($".GetStreamAsync((cmd, _) => ValueTask.FromResult({HelperCall}))"), Stream(DeclareAccount)], Account);

    [Test]
    public async Task Should_warn_for_each_call_outside_of_handler()
        => await AssertFindings(
            [
                Domain + """
                         public abstract class BaseService(IEventStore store) : CommandService<AccountState>(store);

                         public class AccountService(IEventStore store, string id) : BaseService(store) {
                             readonly StreamName _field = GetStream(id);

                             public static StreamName Inherited(string inherited) => GetStream(inherited);

                             public static StreamName Qualified(string qualified) => CommandService<AccountState>.GetStream(qualified);

                             public static StreamName[] Many(string[] ids) => ids.Select(many => GetStream(many)).ToArray();
                         }

                         public class AuditedService(IEventStore store, string id) : NamedService(store, GetStream(id + "-audited"));

                         public abstract class NamedService(IEventStore store, StreamName name) : BaseService(store) {
                             public StreamName Name => name;
                         }
                         """,
                Stream(DeclareAccount),
            ],
            new Finding(StreamHelper, "AccountState", "GetStream(id)"),
            new Finding(StreamHelper, "AccountState", "GetStream(inherited)"),
            new Finding(StreamHelper, "AccountState", "CommandService<AccountState>.GetStream(qualified)"),
            new Finding(StreamHelper, "AccountState", "GetStream(many)"),
            new Finding(StreamHelper, "AccountState", """GetStream(id + "-audited")""")
        );

    [Test]
    public async Task Should_ignore_methods_that_only_look_like_the_helper()
        => await AssertFindings(
            [
                Domain + """
                         public class AccountService(IEventStore store) : CommandService<AccountState>(store) {
                             static new StreamName GetStream(string id) => new($"Bank-{id}");
                             static StreamName GetStream(int id) => new($"Bank-{id}");

                             public static StreamName Text(string id) => GetStream(id);
                             public static StreamName Number(int id) => GetStream(id);
                         }
                         """,
                Stream(DeclareAccount),
            ]
        );

    [Test]
    public async Task Should_ignore_builder_that_only_looks_like_stream_builder()
        => await AssertFindings(
            [
                Service($".GetStream(cmd => {HelperCall})"),
                """
                public class StreamBuilder<TId> { public void For<TState>() { } }

                public static class Other { public static void Declare(StreamBuilder<AccountId> stream) => stream.For<AccountState>(); }
                """,
            ]
        );

    [Test]
    public async Task Should_not_defer_with_domain_checks()
        => await AssertFindings(
            [Service($".GetStream(cmd => {HelperCall})"), Stream(DeclareAccount)],
            new Dictionary<string, string> { ["eventuous_defer_event_checks"] = "true" },
            Account
        );

    [Test]
    public async Task Should_find_declaration_in_generated_code_but_not_warn_there() {
        const string generated = "// <auto-generated/>\n";

        await AssertFindings([Service($".GetStream(cmd => {HelperCall})"), generated + Stream(DeclareAccount)], Account);
        await AssertFindings([generated + Service($".GetStream(cmd => {HelperCall})"), Stream(DeclareAccount)]);
    }

    [Test]
    public async Task Should_mark_diagnostic_reported_at_compilation_end() {
        var descriptor = new EventUsageAnalyzer().SupportedDiagnostics.Single(x => x.Id == StreamHelper);

        await Assert.That(descriptor.DefaultSeverity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(descriptor.CustomTags).Contains(WellKnownDiagnosticTags.CompilationEnd);
    }

    static string Service(string getStream) => Domain + ServiceClass(getStream);

    static string ServiceClass(string getStream, string ns = "")
        => $$"""

             public class AccountService : {{ns}}CommandService<AccountState> {
                 public AccountService({{ns}}IEventStore store) : base(store)
                     => On<Deposit>().InState({{ns}}ExpectedState.Existing){{getStream}}.Act((_, _, _) => []);
             }
             """;

    static string Stream(string configure) => "using System;\n" + StreamClass(configure);

    static string StreamClass(string configure)
        => $$"""

             public static class Persistence {
                 public static void Declare(Eventuous.LogicalStoreBuilder store, Eventuous.EventMap map) => store.Stream<AccountId>("Account", map, {{configure}});
             }
             """;
}
