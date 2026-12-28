// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Eventuous.Extensions.AspNetCore.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Diags = Eventuous.Extensions.AspNetCore.Generators.Diagnostics;

namespace Eventuous.Tests.Extensions.AspNetCore.Analyzers;

public partial class HttpCommandAnnotationTests {
    [Test]
    public async Task Should_report_EVTA005_only_for_command_without_state() {
        const string source
            = """
              using Eventuous;
              using Eventuous.Extensions.AspNetCore.Http;

              public record BookingState : State<BookingState>;

              [HttpCommand(Route = "no-state")]
              public class NoState {}

              [HttpCommand<BookingState>(Route = "own-state")]
              public class OwnState {}

              [HttpCommands<BookingState>]
              public static class Commands {
                  [HttpCommand(Route = "parent-state")]
                  public class ParentState {}
              }
              """;

        var driver = CSharpGeneratorDriver
            .Create([new HttpCommandMappingGenerator().AsSourceGenerator()], parseOptions: new(LanguageVersion.Preview))
            .RunGenerators(CreateCompilation(source));

        var diagnostics = driver.GetRunResult().Diagnostics;

        await Assert.That(diagnostics.Length).IsEqualTo(1);
        await Assert.That(diagnostics[0].Id).IsEqualTo(Diags.MissingStateId);
        await Assert.That(diagnostics[0].Severity).IsEqualTo(DiagnosticSeverity.Info);
        await Assert.That(diagnostics[0].GetMessage()).Contains("'NoState'");
    }
}
