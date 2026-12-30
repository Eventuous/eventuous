// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace Eventuous.Shared.Generators;

// EVTC003: stream names made from the state type when the state is declared in a stream
public sealed partial class EventUsageAnalyzer {
    public const string StreamHelperDiagnosticId = "EVTC003";

    static readonly DiagnosticDescriptor StreamHelperIgnoresDeclaration = new(
        id: StreamHelperDiagnosticId,
        title: "Stream helper ignores the stream declaration",
        messageFormat: "'{0}' is declared in a stream, but this helper names the stream after the state type; "
      + "use .GetId(...) in the command handler to get the declared name",
        category: "Eventuous",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "CommandService<TState>.GetStream(string) makes the stream name from the state type, and it can differ from the declared one. "
      + "Replace .GetStream(...) with .GetId(...) in the command handler to use the declaration. "
      + "To use another stream on purpose, create its StreamName explicitly.",
        // The reporting action needs all the declarations of the compilation
        customTags: WellKnownDiagnosticTags.CompilationEnd
    );

    static void RegisterStreamHelperCheck(CompilationStartAnalysisContext context, KnownTypeSymbols knownTypes) {
        // StreamName CommandService<TState>.GetStream(string)
        var helper = FindMethod(knownTypes.FunctionalCommandService, "GetStream", 1);
        // All overloads of StreamBuilder<TId> StreamBuilder<TId>.For<TState>(...)
        IMethodSymbol[] declarations = [.. knownTypes.StreamBuilder?.GetMembers("For").OfType<IMethodSymbol>() ?? []];

        if (helper == null || declarations.Length == 0) return;

        var calls = new StreamHelperCalls(helper, declarations);

        context.RegisterOperationAction(calls.Analyze, OperationKind.Invocation);
        context.RegisterCompilationEndAction(calls.Report);
    }

    static IMethodSymbol? FindMethod(INamedTypeSymbol? type, string name, int parameterCount)
        => type?.GetMembers(name).OfType<IMethodSymbol>().FirstOrDefault(x => x.Parameters.Length == parameterCount);

    /// <summary>
    /// Calls of the stream name helper and states declared in streams in one compilation.
    /// Collected concurrently, and matched when the compilation ends.
    /// </summary>
    sealed class StreamHelperCalls(IMethodSymbol helper, IMethodSymbol[] declarations) {
        readonly ConcurrentDictionary<ITypeSymbol, bool>               _declaredStates = new(SymbolEqualityComparer.Default);
        readonly ConcurrentBag<(ITypeSymbol State, Location Location)> _calls          = [];

        public void Analyze(OperationAnalysisContext ctx) {
            var call   = (IInvocationOperation)ctx.Operation;
            var method = call.TargetMethod;

            if (declarations.Any(x => Is(method, x))) {
                _declaredStates.TryAdd(method.TypeArguments[0], true);
            }
            else if (Is(method, helper) && !IsPartOfExplicitName(call)) {
                // A derived service inherits the helper, so the containing type is always the base service of the state
                _calls.Add((method.ContainingType.TypeArguments[0], call.Syntax.GetLocation()));
            }
        }

        public void Report(CompilationAnalysisContext ctx) {
            foreach (var (state, location) in _calls) {
                if (_declaredStates.ContainsKey(state)) ctx.ReportDiagnostic(Diagnostic.Create(StreamHelperIgnoresDeclaration, location, state.ToDisplayString()));
            }
        }

        static bool Is(IMethodSymbol method, IMethodSymbol definition) => SymbolEqualityComparer.Default.Equals(method.OriginalDefinition, definition);

        // new StreamName(...) is a deliberate physical name, even if the helper supplies a part of it
        bool IsPartOfExplicitName(IOperation call) {
            for (var parent = call.Parent; parent != null; parent = parent.Parent) {
                if (parent is IObjectCreationOperation creation && SymbolEqualityComparer.Default.Equals(creation.Type, helper.ReturnType)) return true;
            }

            return false;
        }
    }
}
