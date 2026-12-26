// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

// ReSharper disable CognitiveComplexity

namespace Eventuous.Shared.Generators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class EventUsageAnalyzer : DiagnosticAnalyzer {
    public const string DiagnosticId             = "EVTC001";
    public const string NameConflictDiagnosticId = "EVTC002";

    const string DeferDomainChecksOption = "eventuous_defer_event_checks";

    static readonly DiagnosticDescriptor MissingEventTypeName = new(
        id: DiagnosticId,
        title: "Event type has no registered name",
        messageFormat: "Event type '{0}' isn't annotated with [EventType], added to a type mapper, or declared in an event map for this usage",
        category: "Eventuous",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Events are stored under a type name. Annotate the type with [EventType], add it to a type mapper, or declare it in an event map. "
      + "A domain event that a map only reads can be handled by a state, but it can't be stored, and subscriptions get the stored contract. "
      + "If another project declares the event maps, set " + DeferDomainChecksOption + " = true in the global analyzer config "
      + "to leave checking domain events to the application startup.",
        // The reporting action needs all the registrations of the compilation
        customTags: WellKnownDiagnosticTags.CompilationEnd
    );

    static readonly DiagnosticDescriptor EventMapNameConflict = new(
        id: NameConflictDiagnosticId,
        title: "Event map has conflicting type names",
        messageFormat: "The event map names '{0}' as '{1}', but it already names '{2}' as '{3}'",
        category: "Eventuous",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "A stored type has one name, and a name belongs to one stored type. A conflict fails the application startup."
    );

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [MissingEventTypeName, EventMapNameConflict];

    public override void Initialize(AnalysisContext context) {
        // Registrations in generated code count, but nothing is reported there
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(compilationContext => {
            // Resolve well-known type symbols once per compilation
            var compilation = compilationContext.Compilation;
            var knownTypes = new KnownTypeSymbols(compilation);

            // Without these two, annotations and explicit registrations cannot be checked,
            // so any diagnostic would be an unverifiable false positive — stay silent instead
            if (knownTypes.EventTypeAttribute == null || knownTypes.TypeMapper == null) return;

            var events = new EventTypes(knownTypes, ShouldDeferDomainChecks(compilationContext.Options));

            compilationContext.RegisterOperationAction(ctx => AnalyzeInvocation(ctx, knownTypes, events), OperationKind.Invocation);
            compilationContext.RegisterOperationAction(ctx => AnalyzeObjectCreation(ctx, knownTypes, events), OperationKind.ObjectCreation);
            compilationContext.RegisterCompilationEndAction(events.ReportMissingNames);
        });
    }

    static bool ShouldDeferDomainChecks(AnalyzerOptions options)
        => options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue(DeferDomainChecksOption, out var value)
        && string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Cache of well-known type symbols resolved from the compilation.
    /// Symbol comparison against these is the only matching mechanism; if a symbol doesn't resolve,
    /// the corresponding check simply doesn't apply. The metadata names in <see cref="WellKnownTypeNames"/>
    /// are pinned by tests against the real Eventuous assemblies.
    /// </summary>
    sealed class KnownTypeSymbols(Compilation compilation) {
        public INamedTypeSymbol? EventTypeAttribute      { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.EventTypeAttribute);
        public INamedTypeSymbol? TypeMapper              { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.TypeMapper);
        public INamedTypeSymbol? Aggregate               { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.Aggregate);
        public INamedTypeSymbol? State                   { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.State);
        public INamedTypeSymbol? CommandHandlerBuilder   { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.CommandHandlerBuilder);
        public INamedTypeSymbol? IDefineExecution        { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.IDefineExecution);
        public INamedTypeSymbol? ICommandHandlerBuilder  { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.ICommandHandlerBuilder);
        public INamedTypeSymbol? IDefineStoreOrExecution { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.IDefineStoreOrExecution);
        public INamedTypeSymbol? BaseEventHandler        { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.BaseEventHandler);
        public INamedTypeSymbol? EventMap                { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.EventMap);
        public INamedTypeSymbol? EventMapBuilder         { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.EventMapBuilder);

        // GetTypeByMetadataName returns null not only when the type is missing but also when more than
        // one referenced assembly defines it; in the ambiguous case pick the single accessible candidate
        static INamedTypeSymbol? GetBestTypeByMetadataName(Compilation compilation, string metadataName) {
            var type = compilation.GetTypeByMetadataName(metadataName);

            if (type != null) return type;

            INamedTypeSymbol? best = null;

            foreach (var candidate in compilation.GetTypesByMetadataName(metadataName)) {
                if (candidate.DeclaredAccessibility != Accessibility.Public
                 && !SymbolEqualityComparer.Default.Equals(candidate.ContainingAssembly, compilation.Assembly)) continue;

                if (best != null) return null;

                best = candidate;
            }

            return best;
        }
    }

    enum UsageKind {
        /// <summary>A domain event to be stored</summary>
        Write,
        /// <summary>A domain event handled by a state</summary>
        Replay,
        /// <summary>A stored contract handled by a subscription</summary>
        Subscription,
    }

    readonly struct Usage(ITypeSymbol type, UsageKind kind, Location location) {
        public ITypeSymbol Type     { get; } = type;
        public UsageKind   Kind     { get; } = kind;
        public Location    Location { get; } = location;
    }

    /// <summary>
    /// A rule declared by <c>EventMapBuilder</c>. The stored and domain types are the same if the event is stored as is.
    /// </summary>
    readonly struct EventMapRule(ITypeSymbol storedType, ITypeSymbol domainType, bool isWritten) {
        public ITypeSymbol StoredType { get; } = storedType;
        public ITypeSymbol DomainType { get; } = domainType;
        public bool        IsWritten  { get; } = isWritten;
    }

    /// <summary>
    /// Registrations and usages of event types in one compilation. Collected concurrently, and matched when the compilation ends.
    /// It isn't known which event map a host selects, so any of them counts.
    /// </summary>
    sealed class EventTypes(KnownTypeSymbols knownTypes, bool deferDomainChecks) {
        readonly ConcurrentDictionary<ITypeSymbol, bool> _named   = new(SymbolEqualityComparer.Default);
        readonly ConcurrentDictionary<ITypeSymbol, bool> _written = new(SymbolEqualityComparer.Default);
        readonly ConcurrentDictionary<ITypeSymbol, bool> _read    = new(SymbolEqualityComparer.Default);
        readonly ConcurrentBag<Usage>                    _usages  = [];

        public void AddNamedType(ITypeSymbol type) => _named.TryAdd(type, true);

        public void AddRule(EventMapRule rule) {
            AddNamedType(rule.StoredType);
            (rule.IsWritten ? _written : _read).TryAdd(rule.DomainType, true);
        }

        public void AddUsage(ITypeSymbol? type, UsageKind kind, SyntaxNode syntax) {
            if (deferDomainChecks && kind != UsageKind.Subscription) return;
            if (type == null || !IsConcreteEvent(type) || GetEventTypeAttribute(type, knownTypes) != null) return;

            _usages.Add(new(type, kind, syntax.GetLocation()));
        }

        public void ReportMissingNames(CompilationAnalysisContext ctx) {
            // An event passed to State.When inside an Act handler is found twice in the same place
            var reported = new HashSet<Location>();

            foreach (var usage in _usages) {
                if (IsCovered(usage) || !reported.Add(usage.Location)) continue;

                ctx.ReportDiagnostic(Diagnostic.Create(MissingEventTypeName, usage.Location, usage.Type.ToDisplayString()));
            }
        }

        bool IsCovered(Usage usage)
            => _named.ContainsKey(usage.Type)
            || usage.Kind switch {
                UsageKind.Write  => _written.ContainsKey(usage.Type),
                UsageKind.Replay => _written.ContainsKey(usage.Type) || _read.ContainsKey(usage.Type),
                _                => false,
            };
    }

    static void AnalyzeInvocation(OperationAnalysisContext ctx, KnownTypeSymbols knownTypes, EventTypes events) {
        if (ctx.Operation is not IInvocationOperation inv) return;

        var method = inv.TargetMethod;

        if (GetExplicitlyRegisteredType(inv, knownTypes) is { } registeredType) {
            events.AddNamedType(registeredType);

            return;
        }

        if (GetEventMapRule(method, knownTypes) is { } rule) {
            events.AddRule(rule);

            return;
        }

        if (IsEventMapCreate(method, knownTypes)) {
            ReportNameConflicts(ctx, inv, knownTypes);

            return;
        }

        switch (method) {
            // Case 1: Aggregate<T>.Apply<TEvent>(TEvent evt)
            case { Name: "Apply", TypeArguments.Length: 1, Parameters.Length: 1 }: {
                if (IsAggregate(method.ContainingType, knownTypes)) events.AddUsage(method.TypeArguments[0], UsageKind.Write, inv.Syntax);

                return;
            }
            // Case 1b: State<T>.When(...) invocations where an event instance is passed
            case { Name: "When", Parameters.Length: 1 } when IsState(method.ContainingType, knownTypes): {
                var arg = inv.Arguments.Length > 0 ? inv.Arguments[0].Value : null;

                ITypeSymbol? eventType = null;

                if (method.TypeArguments.Length == 1) {
                    eventType = method.TypeArguments[0];
                }

                eventType ??= arg switch {
                    IConversionOperation { Operand.Type: not null } conv => conv.Operand.Type,
                    _                                                    => arg?.Type
                };

                events.AddUsage(eventType, UsageKind.Replay, arg?.Syntax ?? inv.Syntax);

                return;
            }
            // Case 1c: State<T>.On<TEvent>(...) handler registrations
            case { Name: "On", TypeArguments.Length: 1 } when IsState(method.ContainingType, knownTypes):
                events.AddUsage(method.TypeArguments[0], UsageKind.Replay, inv.Syntax);

                return;
            // Case 1d: EventHandler.On<T>(...) handler registrations
            case { Name: "On", TypeArguments.Length: 1 } when IsEventHandler(method.ContainingType, knownTypes):
                events.AddUsage(method.TypeArguments[0], UsageKind.Subscription, inv.Syntax);

                return;
        }

        // Case 2: Functional service: Act/ActAsync handlers
        if (method.Name is "Act" or "ActAsync") {
            // Heuristic: only consider the overloads that accept a delegate and are defined in CommandHandlerBuilder interfaces/classes
            if (!IsFunctionalServiceAct(method, knownTypes)) return;

            foreach (var arg in inv.Arguments) {
                if (GetLambda(arg.Value) is { } lambda) AnalyzeDelegateBodyForEventCreations(lambda.Body, events);
            }
        }
    }

    // Lambdas passed as delegate arguments surface as IDelegateCreationOperation, possibly wrapped in a conversion
    static IAnonymousFunctionOperation? GetLambda(IOperation value)
        => value switch {
            IAnonymousFunctionOperation anon                                                                         => anon,
            IDelegateCreationOperation { Target: IAnonymousFunctionOperation anon }                                  => anon,
            IConversionOperation { Operand: IAnonymousFunctionOperation anon }                                       => anon,
            IConversionOperation { Operand: IDelegateCreationOperation { Target: IAnonymousFunctionOperation anon } } => anon,
            _                                                                                                        => null
        };

    // Finds event instances created in the body of a command handler
    static void AnalyzeDelegateBodyForEventCreations(IBlockOperation? body, EventTypes events) {
        if (body is null) return;

        foreach (var op in body.Descendants()) {
            if (op is IObjectCreationOperation create) events.AddUsage(create.Type, UsageKind.Write, create.Syntax);
        }
    }

    static ITypeSymbol? GetExplicitlyRegisteredType(IInvocationOperation inv, KnownTypeSymbols knownTypes) {
        var method = inv.TargetMethod;

        if (method.Name != "AddType" || !SymbolEqualityComparer.Default.Equals(method.ContainingType, knownTypes.TypeMapper)) return null;

        return method.TypeArguments.Length == 1
            ? method.TypeArguments[0]
            : inv.Arguments.Select(x => x.Value).OfType<ITypeOfOperation>().FirstOrDefault()?.TypeOperand;
    }

    static EventMapRule? GetEventMapRule(IMethodSymbol method, KnownTypeSymbols knownTypes) {
        if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, knownTypes.EventMapBuilder)) return null;

        var types = method.TypeArguments;

        return (method.Name, types.Length) switch {
            ("Map", 1)  => new(types[0], types[0], isWritten: true),
            ("Map", 2)  => new(types[1], types[0], isWritten: true),
            ("Read", 2) => new(types[0], types[1], isWritten: false),
            _           => null
        };
    }

    static bool IsEventMapCreate(IMethodSymbol method, KnownTypeSymbols knownTypes)
        => method.Name == "Create" && SymbolEqualityComparer.Default.Equals(method.ContainingType, knownTypes.EventMap);

    /// <summary>
    /// Compares the constant names given to stored types by one <c>EventMap.Create</c> call.
    /// Only the rules declared by top-level statements of the lambda are certain to end up in the same map,
    /// all other rules are checked at startup.
    /// </summary>
    static void ReportNameConflicts(OperationAnalysisContext ctx, IInvocationOperation create, KnownTypeSymbols knownTypes) {
        if (create.Arguments.Select(x => GetLambda(x.Value)).FirstOrDefault() is not { } lambda) return;

        var names = new Dictionary<ITypeSymbol, string>(SymbolEqualityComparer.Default);
        var types = new Dictionary<string, ITypeSymbol>();

        foreach (var statement in lambda.Body.Operations.OfType<IExpressionStatementOperation>()) {
            foreach (var (declaration, type) in GetRules(statement.Operation, lambda, knownTypes)) {
                if (GetConstantName(declaration, type, knownTypes) is not { } name) continue;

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

    static string? GetConstantName(IInvocationOperation declaration, ITypeSymbol storedType, KnownTypeSymbols knownTypes) {
        var argument = declaration.Arguments.FirstOrDefault(x => x.Parameter?.Type.SpecialType == SpecialType.System_String);

        // A rule without a name uses the one from the attribute
        var name = argument == null
            ? GetEventTypeAttribute(storedType, knownTypes)?.ConstructorArguments.FirstOrDefault().Value as string
            : argument.Value.ConstantValue is { HasValue: true, Value: string value } ? value : null;

        // The builder rejects blank names for another reason
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    // In a chain of calls, the syntax of each call starts at the beginning of the chain
    static Location GetDeclarationLocation(SyntaxNode syntax)
        => syntax is InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax { Name: var method } }
            ? Location.Create(syntax.SyntaxTree, TextSpan.FromBounds(method.SpanStart, syntax.Span.End))
            : syntax.GetLocation();

    static void AnalyzeObjectCreation(OperationAnalysisContext ctx, KnownTypeSymbols knownTypes, EventTypes events) {
        // Global safety net for method groups passed into Act where we couldn't traverse the body via the invocation site.
        // If the object creation is within a method that appears to be an Act handler (returns NewEvents/ IEnumerable<object>), warn.
        if (ctx.Operation is not IObjectCreationOperation create) return;

        var created = create.Type;

        if (created is null || !IsConcreteEvent(created)) return;

        var method = GetEnclosingMethod(ctx.Operation);

        if (method == null) return;

        // Creations inside lambdas passed to Act/ActAsync are reported by the invocation traversal; skip them here
        if (ReturnsNewEvents(method) && !IsWithinFunctionalActInvocation(create, knownTypes)) {
            events.AddUsage(created, UsageKind.Write, create.Syntax);
        }
    }

    static bool IsWithinFunctionalActInvocation(IOperation op, KnownTypeSymbols knownTypes) {
        for (var p = op.Parent; p != null; p = p.Parent) {
            if (p is IInvocationOperation inv && IsFunctionalServiceAct(inv.TargetMethod, knownTypes)) return true;
        }

        return false;
    }

    static IMethodSymbol? GetEnclosingMethod(IOperation op) {
        for (var p = op.Parent; p != null; p = p.Parent) {
            switch (p) {
                case IAnonymousFunctionOperation anon:
                    return anon.Symbol;
                case ILocalFunctionOperation local:
                    return local.Symbol;
                case IMethodBodyOperation body:
                    return body.SemanticModel?.GetEnclosingSymbol(body.Syntax.SpanStart) as IMethodSymbol;
            }
        }

        return null;
    }

    static bool ReturnsNewEvents(IMethodSymbol method) {
        // NewEvents is a global alias for IEnumerable<object> within Eventuous; we’ll detect either the alias name or the underlying type
        var ret = method.ReturnType;

        return ret switch {
            null => false,
            // Check if it's an array
            IArrayTypeSymbol { ElementType.SpecialType: SpecialType.System_Object } => true,
            // Check name first (alias would appear as IEnumerable<object> in symbols, so rely on namespace/type)
            INamedTypeSymbol named when IsIEnumerableOfObject(named) => true,
            _                                                        => false
        };
    }

    static bool IsIEnumerableOfObject(INamedTypeSymbol type) {
        if (type.Name == "IEnumerable" && type.ContainingNamespace.ToDisplayString() == "System.Collections.Generic" && type.TypeArguments.Length == 1) {
            return type.TypeArguments[0] is { SpecialType: SpecialType.System_Object };
        }

        return false;
    }

    // Walk base types to check if the type derives from Eventuous.Aggregate<>
    static bool IsAggregate(INamedTypeSymbol? type, KnownTypeSymbols knownTypes) => DerivesFrom(type, knownTypes.Aggregate);

    // Walk base types to check if the type derives from Eventuous.State<>
    static bool IsState(INamedTypeSymbol? type, KnownTypeSymbols knownTypes) => DerivesFrom(type, knownTypes.State);

    static bool IsEventHandler(INamedTypeSymbol? type, KnownTypeSymbols knownTypes) => DerivesFrom(type, knownTypes.BaseEventHandler);

    static bool DerivesFrom(INamedTypeSymbol? type, INamedTypeSymbol? baseDefinition) {
        if (baseDefinition == null) return false;

        for (var t = type; t != null; t = t.BaseType) {
            if (SymbolEqualityComparer.Default.Equals(t.OriginalDefinition, baseDefinition)) return true;
        }

        return false;
    }

    static bool IsFunctionalServiceAct(IMethodSymbol method, KnownTypeSymbols knownTypes) {
        // We only care about the Act methods from CommandHandlerBuilder and the related interfaces in Eventuous namespace.
        // The containing type at the call site is a constructed generic, so compare its original definition.
        if (method.Name is not ("Act" or "ActAsync")) return false;

        var definition = method.ContainingType?.OriginalDefinition;

        if (definition == null) return false;

        return SymbolEqualityComparer.Default.Equals(definition, knownTypes.CommandHandlerBuilder)
            || SymbolEqualityComparer.Default.Equals(definition, knownTypes.IDefineExecution)
            || SymbolEqualityComparer.Default.Equals(definition, knownTypes.ICommandHandlerBuilder)
            || SymbolEqualityComparer.Default.Equals(definition, knownTypes.IDefineStoreOrExecution);
    }

    // System.Object is excluded: an object-typed value (e.g. StreamEvent.Payload or IMessageConsumeContext.Message)
    // carries a runtime-resolved event type, so there is nothing to annotate at the call site.
    // The System namespace is excluded as a whole: framework types constructed inside handlers
    // (List<object>, DateTime, ...) are never domain events.
    static bool IsConcreteEvent(ITypeSymbol type)
        => type.SpecialType is not SpecialType.System_Object
        && type.TypeKind is TypeKind.Class or TypeKind.Struct
        && !IsInSystemNamespace(type);

    static bool IsInSystemNamespace(ITypeSymbol type) {
        for (var ns = type.ContainingNamespace; ns is { IsGlobalNamespace: false }; ns = ns.ContainingNamespace) {
            if (ns.ContainingNamespace is { IsGlobalNamespace: true }) return ns.Name == "System";
        }

        return false;
    }

    static AttributeData? GetEventTypeAttribute(ITypeSymbol type, KnownTypeSymbols knownTypes)
        => type.GetAttributes().FirstOrDefault(a => SymbolEqualityComparer.Default.Equals(a.AttributeClass, knownTypes.EventTypeAttribute));
}
