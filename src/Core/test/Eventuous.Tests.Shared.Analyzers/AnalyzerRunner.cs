// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Diagnostics.CodeAnalysis;
using System.Reflection;
using Eventuous.Shared.Generators;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Eventuous.Tests.Shared.Analyzers;

/// <summary>
/// Compiles sources in memory and runs <see cref="EventUsageAnalyzer"/> on them.
/// </summary>
static class AnalyzerRunner {
    static readonly string[] KnownIds = [EventUsageAnalyzer.DiagnosticId, EventUsageAnalyzer.NameConflictDiagnosticId, EventUsageAnalyzer.StreamHelperDiagnosticId];

    public static async Task<Diagnostic[]> GetAnalyzerDiagnostics(
            Compilation                 compilation,
            bool                        allowCompilationErrors = false,
            Dictionary<string, string>? globalOptions          = null
        ) {
        if (!allowCompilationErrors) {
            var errors = compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).ToArray();
            await Assert.That(errors).IsEmpty();
        }

        var options       = new AnalyzerOptions([], new GlobalOptionsProvider(globalOptions ?? []));
        var withAnalyzers = compilation.WithAnalyzers([new EventUsageAnalyzer()], options);
        var diagnostics   = await withAnalyzers.GetAnalyzerDiagnosticsAsync();

        // Fail on unexpected diagnostics, including analyzer failures such as AD0001.
        await Assert.That(diagnostics.Where(d => !KnownIds.Contains(d.Id))).IsEmpty();

        return [.. diagnostics];
    }

    public static CSharpCompilation CreateCompilation(string source, bool includeSharedAssembly = true)
        => CreateCompilation([("Source.cs", source)], includeSharedAssembly);

    public static CSharpCompilation CreateCompilation((string Path, string Source)[] sources, bool includeSharedAssembly = true, bool includeEventMap = true) {
        var syntaxTrees = sources.Select(x => CSharpSyntaxTree.ParseText(x.Source, new(LanguageVersion.Preview), x.Path));

        var refs = new List<MetadataReference> {
            MetadataReference.CreateFromFile(typeof(object).GetTypeInfo().Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Enumerable).GetTypeInfo().Assembly.Location),
            MetadataReference.CreateFromFile(typeof(State<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(Aggregate<>).Assembly.Location),
            MetadataReference.CreateFromFile(typeof(JetBrains.Annotations.UsedImplicitlyAttribute).Assembly.Location),
        };

        if (includeSharedAssembly) {
            refs.Add(MetadataReference.CreateFromFile(typeof(EventTypeAttribute).Assembly.Location));
            refs.Add(MetadataReference.CreateFromFile(typeof(Eventuous.Subscriptions.EventHandler).Assembly.Location));
            refs.Add(MetadataReference.CreateFromFile(typeof(ExpectedState).Assembly.Location));
            refs.Add(MetadataReference.CreateFromFile(typeof(IEventStore).Assembly.Location));
        }

        if (includeEventMap) refs.Add(MetadataReference.CreateFromFile(typeof(EventMap).Assembly.Location));

        // Add runtime assemblies to resolve core types (DateTime, ValueTask, etc.)
        var runtimeDir = Path.GetDirectoryName(typeof(object).Assembly.Location)!;
        refs.AddRange(Directory.GetFiles(runtimeDir, "System.*.dll").Select(dll => MetadataReference.CreateFromFile(dll)));

        refs.Add(MetadataReference.CreateFromFile(Path.Combine(runtimeDir, "netstandard.dll")));

        return CSharpCompilation.Create(
            assemblyName: "Analyzer_Tests_Assembly",
            syntaxTrees: syntaxTrees,
            references: refs.DistinctBy(x => x.Display),
            options: new(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Debug,
                specificDiagnosticOptions: [new("CS1701", ReportDiagnostic.Suppress)]
            )
        );
    }

    public static Task AssertFindings(string[] sources, params Finding[] expected) => AssertFindings(sources, [], expected);

    public static async Task AssertFindings(string[] sources, Dictionary<string, string> globalOptions, params Finding[] expected) {
        var compilation = CreateCompilation([.. sources.Select((source, i) => ($"{i}.cs", source))]);
        var diagnostics = await GetAnalyzerDiagnostics(compilation, globalOptions: globalOptions);

        await Assert.That(diagnostics.Select(ToFinding)).IsEquivalentTo(expected);
    }

    // The first quoted value in all messages is the reported type
    public static Finding ToFinding(Diagnostic diagnostic)
        => new(diagnostic.Id, diagnostic.GetMessage().Split('\'')[1], diagnostic.Location.SourceTree!.GetText().ToString(diagnostic.Location.SourceSpan));

    // The properties are only compared
    // ReSharper disable NotAccessedPositionalProperty.Global
    public record Finding(string Id, string Type, string Code);
    // ReSharper restore NotAccessedPositionalProperty.Global

    sealed class GlobalOptionsProvider(Dictionary<string, string> globalOptions) : AnalyzerConfigOptionsProvider {
        public override AnalyzerConfigOptions GlobalOptions { get; } = new Options(globalOptions);

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree) => new Options([]);

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile) => new Options([]);
    }

    sealed class Options(Dictionary<string, string> values) : AnalyzerConfigOptions {
        public override bool TryGetValue(string key, [NotNullWhen(true)] out string? value) => values.TryGetValue(key, out value);
    }
}
