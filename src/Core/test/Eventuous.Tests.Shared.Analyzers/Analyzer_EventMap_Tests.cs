// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Shared.Generators;
using Microsoft.CodeAnalysis;
using static Eventuous.Tests.Shared.Analyzers.AnalyzerRunner;

namespace Eventuous.Tests.Shared.Analyzers;

public class Analyzer_EventMap_Tests {
    const string MissingName  = "EVTC001";
    const string NameConflict = "EVTC002";

    const string Usings = """
                          using System;
                          using System.Collections.Generic;
                          using Eventuous;

                          """;

    const string Domain = Usings + """
                                   public record Deposited(decimal Amount);
                                   public record DepositV1(long Cents);
                                   public record DepositV2(decimal Amount);
                                   public record Deposit(decimal Amount);

                                   public record AccountState : State<AccountState> {
                                       public AccountState() => On<Deposited>((state, _) => state);

                                       public static AccountState Replay(AccountState state, Deposited replayed) => state.When(replayed);
                                   }

                                   public class Account : Aggregate<AccountState> {
                                       public void Deposit() => Apply(new Deposited(1));
                                   }

                                   public class AccountService : CommandService<AccountState> {
                                       public AccountService(IEventStore store) : base(store)
                                           => On<Deposit>()
                                               .InState(ExpectedState.New)
                                               .GetStream(_ => new StreamName("Account-42"))
                                               .Act(cmd => new object[] { new Deposited(cmd.Amount) });
                                   }
                                   """;

    const string Handlers = """
                            public class DomainHandler : Eventuous.Subscriptions.EventHandler {
                                public DomainHandler() => On<Deposited>(_ => default);
                            }

                            public class StoredHandler : Eventuous.Subscriptions.EventHandler {
                                public StoredHandler() => On<DepositV2>(_ => default);
                            }
                            """;

    const string UseMap = """
                          public static class Subscriptions {
                              public static void Configure(Eventuous.Subscriptions.Registrations.SubscriptionBuilder builder, Eventuous.EventMap map)
                                  => builder.UseEventMap(map);
                          }
                          """;

    const string MapToV2  = """m.Map<Deposited, DepositV2>("deposited.v2", e => new(e.Amount), e => new(e.Amount));""";
    const string ReadV1   = """m.Read<DepositV1, Deposited>("deposited.v1", e => new(e.Cents / 100m));""";
    const string ReadV2   = """m.Read<DepositV2, Deposited>("deposited.v2", e => new(e.Amount));""";
    const string OptionId = "eventuous_defer_event_checks";

    static readonly Finding StateOn   = new(MissingName, "Deposited", "On<Deposited>((state, _) => state)");
    static readonly Finding StateWhen = new(MissingName, "Deposited", "replayed");
    static readonly Finding Apply     = new(MissingName, "Deposited", "Apply(new Deposited(1))");
    static readonly Finding Act       = new(MissingName, "Deposited", "new Deposited(cmd.Amount)");
    static readonly Finding DomainOn  = new(MissingName, "Deposited", "On<Deposited>(_ => default)");
    static readonly Finding StoredOn  = new(MissingName, "DepositV2", "On<DepositV2>(_ => default)");

    [Test]
    public async Task Should_warn_once_for_each_usage_without_registration()
        => await AssertFindings([Domain, Handlers], StateOn, StateWhen, Apply, Act, DomainOn, StoredOn);

    [Test]
    [Arguments("mapper.AddType<Deposited>(\"deposited\")")]
    [Arguments("mapper.AddType(typeof(Deposited), \"deposited\")")]
    [Arguments("mapper.AddType(name: \"deposited\", type: typeof(Deposited))")]
    public async Task Should_find_type_mapper_registration_in_another_file(string registration)
        => await AssertFindings(
            [Domain, Handlers, $"public static class Types {{ public static void Register(Eventuous.TypeMapper mapper) => {registration}; }}"],
            StoredOn
        );

    [Test]
    public async Task Should_cover_all_usages_of_type_stored_as_is()
        => await AssertFindings([Domain, Handlers, Map("""m.Map<Deposited>("deposited");""")], StoredOn);

    [Test]
    public async Task Should_cover_domain_event_and_stored_contract_by_map()
        => await AssertFindings([Domain, Handlers, Map(MapToV2)], DomainOn);

    [Test]
    public async Task Should_cover_only_replay_of_domain_event_by_read()
        => await AssertFindings([Domain, Handlers, Map(ReadV1)], Apply, Act, DomainOn, StoredOn);

    [Test]
    public async Task Should_cover_stored_contract_by_read()
        => await AssertFindings([Domain, Handlers, Map(ReadV2)], Apply, Act, DomainOn);

    [Test]
    public async Task Should_cover_domain_handler_if_subscription_uses_map()
        => await AssertFindings([Domain, Handlers, Map(MapToV2), UseMap]);

    [Test]
    public async Task Should_cover_domain_handler_by_read()
        => await AssertFindings([Domain, Handlers, Map(ReadV1), UseMap], Apply, Act, StoredOn);

    [Test]
    public async Task Should_warn_domain_handler_if_map_does_not_produce_it()
        => await AssertFindings([Domain, Handlers, Map("""m.Map<DepositV1>("deposited.v1");"""), UseMap], StateOn, StateWhen, Apply, Act, DomainOn, StoredOn);

    [Test]
    public async Task Should_not_defer_domain_handler()
        => await AssertFindings([Domain, Handlers, UseMap], new Dictionary<string, string> { [OptionId] = "true" }, DomainOn, StoredOn);

    [Test]
    public async Task Should_cover_only_domain_event_by_map_without_names()
        => await AssertFindings(
            [
                Domain, Handlers,
                Map("m.Map<Deposited, DepositV2>(e => new(e.Amount), e => new(e.Amount)).Read<DepositV1, Deposited>(e => new(e.Cents / 100m));"),
            ],
            DomainOn, StoredOn
        );

    [Test]
    public async Task Should_not_warn_for_domain_usage_of_stored_contract()
        => await AssertFindings(
            [Domain, Map(MapToV2), Usings + "public record ContractState : State<ContractState> { public ContractState() => On<DepositV2>((state, _) => state); }"]
        );

    [Test]
    public async Task Should_find_map_rules_outside_of_create_call()
        => await AssertFindings(
            [Domain, Usings + $"public static class Rules {{ public static void AddDeposits(this EventMapBuilder m) {{ {MapToV2} }} }}"]
        );

    [Test]
    public async Task Should_find_map_in_generated_code()
        => await AssertFindings([Domain, "// <auto-generated/>\n" + Map(MapToV2)]);

    [Test]
    public async Task Should_not_warn_in_generated_code()
        => await AssertFindings(["// <auto-generated/>\n" + Domain, Map("""m.Map<DepositV1>("a"); m.Map<DepositV1>("b");""", "// <auto-generated/>\n")]);

    [Test]
    public async Task Should_ignore_builder_that_only_looks_like_event_map_builder()
        => await AssertFindings(
            [
                Domain,
                """
                public class EventMapBuilder { public void Map<T>(string name) { } }

                public static class Other {
                    public static void Declare(EventMapBuilder m) {
                        m.Map<Deposited>("a");
                        m.Map<Deposited>("b");
                    }
                }
                """,
            ],
            StateOn, StateWhen, Apply, Act
        );

    [Test]
    public async Task Should_report_event_replayed_and_returned_at_the_same_place_once()
        => await AssertFindings(
            [
                Usings + """
                         public record Opened;
                         public record Open;
                         public record OpenState : State<OpenState>;

                         public class OpenService : CommandService<OpenState> {
                             public OpenService(IEventStore store) : base(store)
                                 => On<Open>()
                                     .InState(ExpectedState.New)
                                     .GetStream(_ => new StreamName("Open-1"))
                                     .Act(_ => new object[] { new OpenState().When(new Opened()) });
                         }
                         """,
            ],
            new Finding(MissingName, "OpenState", "new OpenState()"),
            new Finding(MissingName, "Opened", "new Opened()")
        );

    [Test]
    public async Task Should_keep_checks_without_event_map_assembly() {
        var compilation = CreateCompilation([("0.cs", Domain), ("1.cs", Handlers)], includeEventMap: false);

        // The base command service refers to the serialization assembly
        var diagnostics = await GetAnalyzerDiagnostics(compilation, allowCompilationErrors: true);

        await Assert.That(diagnostics.Select(ToFinding)).IsEquivalentTo([StateOn, StateWhen, Apply, Act, DomainOn, StoredOn]);
    }

    [Test]
    [Arguments("true")]
    [Arguments("True")]
    public async Task Should_defer_only_domain_usages(string value)
        => await AssertFindings([Domain, Handlers], new Dictionary<string, string> { [OptionId] = value }, DomainOn, StoredOn);

    [Test]
    [Arguments("false")]
    [Arguments("yes")]
    public async Task Should_not_defer_without_true(string value)
        => await AssertFindings([Domain], new Dictionary<string, string> { [OptionId] = value }, StateOn, StateWhen, Apply, Act);

    [Test]
    public async Task Should_respect_pragma()
        => await AssertFindings(["#pragma warning disable EVTC001\n" + Domain, Handlers], DomainOn, StoredOn);

    [Test]
    public async Task Should_mark_diagnostic_reported_at_compilation_end() {
        var descriptor = new EventUsageAnalyzer().SupportedDiagnostics.Single(x => x.Id == MissingName);

        await Assert.That(descriptor.DefaultSeverity).IsEqualTo(DiagnosticSeverity.Warning);
        await Assert.That(descriptor.CustomTags).Contains(WellKnownDiagnosticTags.CompilationEnd);
    }

    [Test]
    public async Task Should_describe_all_ways_to_register_event() {
        var diagnostics = await GetAnalyzerDiagnostics(CreateCompilation(Usings + "public record E; public record S : State<S> { public S() => On<E>((s, _) => s); }"));

        await Assert.That(diagnostics.Single().GetMessage())
            .IsEqualTo("Event type 'E' isn't annotated with [EventType], added to a type mapper, or declared in an event map for this usage");
    }

    [Test]
    public async Task Should_warn_for_two_names_of_one_type() {
        var diagnostics = await GetAnalyzerDiagnostics(CreateCompilation([("0.cs", Domain), ("1.cs", Map(MapToV2 + """ m.Map<DepositV2>("other");"""))]));

        var diagnostic = diagnostics.Single();
        await Assert.That(ToFinding(diagnostic)).IsEqualTo(new(NameConflict, "DepositV2", """Map<DepositV2>("other")"""));
        await Assert.That(diagnostic.GetMessage()).IsEqualTo("The event map names 'DepositV2' as 'other', but it already names 'DepositV2' as 'deposited.v2'");
    }

    [Test]
    public async Task Should_warn_for_one_name_of_two_types() {
        var diagnostics = await GetAnalyzerDiagnostics(CreateCompilation([("0.cs", Domain), ("1.cs", Map(MapToV2 + """ m.Map<DepositV1>("deposited.v2");"""))]));

        var diagnostic = diagnostics.Single();
        await Assert.That(ToFinding(diagnostic)).IsEqualTo(new(NameConflict, "DepositV1", """Map<DepositV1>("deposited.v2")"""));
        await Assert.That(diagnostic.GetMessage()).IsEqualTo("The event map names 'DepositV1' as 'deposited.v2', but it already names 'DepositV2' as 'deposited.v2'");
    }

    [Test]
    public async Task Should_warn_for_conflict_in_chained_calls()
        => await AssertFindings(
            [Domain, MapExpression("""m.Map<Deposited>("a").Map<DepositV1>("b").Map<DepositV2>("a")""")],
            new Finding(NameConflict, "DepositV2", """Map<DepositV2>("a")""")
        );

    [Test]
    public async Task Should_check_constant_names()
        => await AssertFindings(
            [Domain, Map("""const string name = "a"; m.Map<Deposited>(name); m.Map<DepositV1>("" + "a");""")],
            new Finding(NameConflict, "DepositV1", """Map<DepositV1>("" + "a")""")
        );

    [Test]
    // One type: the rules name it differently, if the attribute counts
    [Arguments("""m.Map<Deposited, First>("other", e => new(e.Amount), e => new(e.Amount)); m.Read<First, Deposited>(e => new(e.Amount));""")]
    // Two types with one name, if the attribute counts
    [Arguments("""m.Map<Deposited, DepositV2>("deposited", e => new(e.Amount), e => new(e.Amount)); m.Read<First, Deposited>(e => new(e.Amount));""")]
    [Arguments("m.Map<Deposited, First>(e => new(e.Amount), e => new(e.Amount)); m.Read<Second, Deposited>(e => new(e.Amount));")]
    public async Task Should_ignore_rules_without_name(string rules)
        // The type mapper can have another name for the type, and it wins over the attribute
        => await AssertFindings(
            [
                Domain,
                """
                [Eventuous.EventType("deposited")] public record First(decimal Amount);
                [Eventuous.EventType("deposited")] public record Second(decimal Amount);
                """,
                Map(rules),
            ]
        );

    [Test]
    [Arguments("""m.AddDeposits().Map<DepositV2>("a");""")]
    [Arguments("""var builder = m; builder.Map<DepositV2>("a");""")]
    [Arguments("""_ = m.Map<DepositV2>("a");""")]
    public async Task Should_ignore_rules_not_chained_from_lambda_parameter(string rules)
        => await AssertFindings(
            [
                Domain,
                Usings + "public static class Rules { public static EventMapBuilder AddDeposits(this EventMapBuilder m) => m; }",
                Map("""m.Map<Deposited>("a"); """ + rules),
            ]
        );

    [Test]
    public async Task Should_warn_for_each_conflicting_declaration()
        => await AssertFindings(
            [Domain, Map("""m.Map<Deposited>("a"); m.Map<DepositV1>("a"); m.Map<DepositV2>("a");""")],
            new Finding(NameConflict, "DepositV1", """Map<DepositV1>("a")"""),
            new Finding(NameConflict, "DepositV2", """Map<DepositV2>("a")""")
        );

    [Test]
    // Repeating the same rule is harmless
    [Arguments("""m.Map<Deposited>("a"); m.Map<Deposited>("a");""")]
    // Names are compared as they are stored
    [Arguments("""m.Map<Deposited>("a"); m.Map<DepositV1>("A");""")]
    // Names that aren't constant are checked at startup
    [Arguments("""var name = "a"; m.Map<Deposited>(name); m.Map<DepositV1>("a"); m.Map<DepositV1>(name);""")]
    // Only one of the branches runs
    [Arguments("""if (DateTime.Now.Year > 2000) m.Map<Deposited>("a"); else m.Map<Deposited>("b");""")]
    public async Task Should_not_warn_without_certain_conflict(string rules)
        => await AssertFindings([Domain, Map("""m.Map<DepositV2>("z");""" + rules)]);

    [Test]
    public async Task Should_check_each_map_separately()
        => await AssertFindings(
            [
                Domain,
                Map("""m.Map<Deposited>("a"); EventMap.Create(inner => { inner.Map<Deposited>("b"); inner.Map<DepositV1>("a"); });"""),
                Usings + """public static class SecondMap { public static readonly EventMap Value = EventMap.Create(m => m.Map<Deposited>("c")); }""",
            ]
        );

    static string Map(string rules, string prefix = "") => prefix + Usings + $"public static class TestMap {{ public static readonly EventMap Value = EventMap.Create(m => {{ {rules} }}); }}";

    static string MapExpression(string rules) => Usings + $"public static class TestMap {{ public static readonly EventMap Value = EventMap.Create(m => {rules}); }}";
}
