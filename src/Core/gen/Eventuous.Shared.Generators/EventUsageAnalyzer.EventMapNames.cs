// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Eventuous.Shared.Generators;

// EVTC002: conflicting names within one event map
public sealed partial class EventUsageAnalyzer {
    public const string NameConflictDiagnosticId = "EVTC002";

    static readonly DiagnosticDescriptor EventMapNameConflict = new(
        id: NameConflictDiagnosticId,
        title: "Event map has conflicting type names",
        messageFormat: "The event map names '{0}' as '{1}', but it already names '{2}' as '{3}'",
        category: "Eventuous",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A stored type has one name, and a name belongs to one stored type. A conflict fails the application startup."
    );

    static bool IsEventMapCreate(IMethodSymbol method, KnownTypeSymbols knownTypes)
        => method.Name == "Create" && SymbolEqualityComparer.Default.Equals(method.ContainingType, knownTypes.EventMap);

    /// <summary>
    /// Compares the constant names given to stored types by one <c>EventMap.Create</c> call.
    /// Only the rules declared by top-level statements of the lambda, in a chain of calls that starts at its parameter,
    /// are certain to end up in the same map. All other rules are skipped here and checked at startup: conditional ones,
    /// and those called on a variable or on the result of another method, or assigned to something.
    /// </summary>
    static void ReportNameConflicts(OperationAnalysisContext ctx, IInvocationOperation create, KnownTypeSymbols knownTypes) {
        if (create.Arguments.Select(x => GetLambda(x.Value)).FirstOrDefault() is not { } lambda) return;

        var names = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        var types = new Dictionary<string, ITypeSymbol>();

        foreach (var statement in lambda.Body.Operations.OfType<IExpressionStatementOperation>()) {
            foreach (var (declaration, type) in GetRules(statement.Operation, lambda, knownTypes)) {
                if (GetConstantName(declaration) is not { } name) continue;

                if (names.TryGetValue(type, out var otherName)) {
                    if (otherName != name) Report(declaration, type, name, type, otherName);
                }
                else if (types.TryGetValue(name, out var otherType)) {
                    Report(declaration, type, name, otherType, name);
                }
                else {
                    names.Add(type, name);
                    types.Add(name, type);
                }
            }
        }

        return;

        void Report(IInvocationOperation declaration, ITypeSymbol type, string name, ITypeSymbol existingType, string existingName)
            => ctx.ReportDiagnostic(
                Diagnostic.Create(
                    EventMapNameConflict,
                    GetDeclarationLocation(declaration.Syntax),
                    type.ToDisplayString(),
                    name,
                    existingType.ToDisplayString(),
                    existingName
                )
            );
    }

    /// <summary>
    /// Gets the rules declared by a chain of calls on the builder of the map, in the order of their execution.
    /// </summary>
    static IEnumerable<(IInvocationOperation Declaration, ITypeSymbol StoredType)> GetRules(
            IOperation                  expression,
            IAnonymousFunctionOperation lambda,
            KnownTypeSymbols            knownTypes
        ) {
        var rules   = new Stack<(IInvocationOperation, ITypeSymbol)>();
        var current = expression;

        while (current is IInvocationOperation { Instance: { } instance } inv && GetEventMapRule(inv.TargetMethod, knownTypes) is { } rule) {
            rules.Push((inv, rule.StoredType));
            current = instance;
        }

        return current is IParameterReferenceOperation { Parameter: var parameter } && SymbolEqualityComparer.Default.Equals(parameter, lambda.Symbol.Parameters[0])
            ? rules
            : [];
    }

    // Without a name argument, the name comes from the type mapper, where a registration wins over the attribute.
    // The builder rejects blank names for another reason.
    static string? GetConstantName(IInvocationOperation declaration) {
        var argument = declaration.Arguments.FirstOrDefault(x => x.Parameter?.Type.SpecialType == SpecialType.System_String);

        return argument?.Value.ConstantValue is { HasValue: true, Value: string name } && !string.IsNullOrWhiteSpace(name) ? name : null;
    }

    // In a chain of calls, the syntax of each call starts at the beginning of the chain
    static Location GetDeclarationLocation(SyntaxNode syntax)
        => syntax is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: var method } }
            ? Location.Create(syntax.SyntaxTree, TextSpan.FromBounds(method.SpanStart, syntax.Span.End))
            : syntax.GetLocation();
}
