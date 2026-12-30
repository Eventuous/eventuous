// Copyright (C) Eventuous HQ OÜ. All rights reserved
// Licensed under the Apache License, Version 2.0.

using System.Collections.Concurrent;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

// ReSharper disable CognitiveComplexity

namespace Eventuous.Shared.Generators;

[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed partial class EventUsageAnalyzer : DiagnosticAnalyzer {
    public const string DiagnosticId = "EVTC001";

    const string DeferDomainChecksOption = "eventuous_defer_event_checks";

    static readonly DiagnosticDescriptor MissingEventTypeName = new(
        id: DiagnosticId,
        title: "Event type has no registered name",
        messageFormat: "Event type '{0}' isn't annotated with [EventType], added to a type mapper, or declared in an event map for this usage",
        category: "Eventuous",
        defaultSeverity: DiagnosticSeverity.Warning,
        isEnabledByDefault: true,
        description: "Events are stored under a type name. Annotate the type with [EventType], add it to a type mapper, or declare it in an event map. "
      + "A domain event that a map only reads can be handled by a state, but it can't be stored. "
      + "Subscriptions get the stored contract, unless they convert it to the domain event with UseEventMap. "
      + "If another project declares the event maps, set " + DeferDomainChecksOption + " = true in the global analyzer config "
      + "to leave checking domain events to the application startup.",
        // The reporting action needs all the registrations of the compilation
        customTags: WellKnownDiagnosticTags.CompilationEnd
    );

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [MissingEventTypeName, EventMapNameConflict, StreamHelperIgnoresDeclaration];

    public override void Initialize(AnalysisContext context) {
        // Registrations in generated code count, but nothing is reported there
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.Analyze);
        context.EnableConcurrentExecution();

        context.RegisterCompilationStartAction(compilationContext => {
            // Resolve well-known type symbols once per compilation
            var compilation = compilationContext.Compilation;
            var knownTypes = new KnownTypeSymbols(compilation);

            RegisterStreamHelperCheck(compilationContext, knownTypes);

            // Without these two, annotations and explicit registrations cannot be checked,
            // so any diagnostic about event types would be an unverifiable false positive — stay silent instead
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
        public INamedTypeSymbol? EventTypeAttribute       { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.EventTypeAttribute);
        public INamedTypeSymbol? TypeMapper               { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.TypeMapper);
        public INamedTypeSymbol? Aggregate                { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.Aggregate);
        public INamedTypeSymbol? State                    { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.State);
        public INamedTypeSymbol? CommandHandlerBuilder    { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.CommandHandlerBuilder);
        public INamedTypeSymbol? IDefineExecution         { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.IDefineExecution);
        public INamedTypeSymbol? ICommandHandlerBuilder   { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.ICommandHandlerBuilder);
        public INamedTypeSymbol? IDefineStoreOrExecution  { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.IDefineStoreOrExecution);
        public INamedTypeSymbol? BaseEventHandler         { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.BaseEventHandler);
        public INamedTypeSymbol? SubscriptionBuilder      { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.SubscriptionBuilder);
        public INamedTypeSymbol? EventMap                 { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.EventMap);
        public INamedTypeSymbol? EventMapBuilder          { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.EventMapBuilder);
        public INamedTypeSymbol? FunctionalCommandService { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.FunctionalCommandService);
        public INamedTypeSymbol? StreamBuilder            { get; } = GetBestTypeByMetadataName(compilation, WellKnownTypeNames.StreamBuilder);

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
        /// <summary>A stored contract handled by a subscription, or a domain event if the subscription uses event maps</summary>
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
    readonly struct EventMapRule(ITypeSymbol storedType, ITypeSymbol domainType, bool isWritten, bool hasName) {
        public ITypeSymbol StoredType { get; } = storedType;
        public ITypeSymbol DomainType { get; } = domainType;
        public bool        IsWritten  { get; } = isWritten;
        /// <summary>Without a name, the stored contract must get it elsewhere</summary>
        public bool        HasName    { get; } = hasName;
    }

    /// <summary>
    /// Registrations and usages of event types in one compilation. Collected concurrently, and matched when the compilation ends.
    /// It isn't known which event map a host selects, so any of them counts. The same goes for maps used by subscriptions.
    /// </summary>
    sealed class EventTypes(KnownTypeSymbols knownTypes, bool deferDomainChecks) {
        readonly ConcurrentDictionary<ITypeSymbol, bool> _named   = new(SymbolEqualityComparer.Default);
        readonly ConcurrentDictionary<ITypeSymbol, bool> _stored  = new(SymbolEqualityComparer.Default);
        readonly ConcurrentDictionary<ITypeSymbol, bool> _written = new(SymbolEqualityComparer.Default);
        readonly ConcurrentDictionary<ITypeSymbol, bool> _read    = new(SymbolEqualityComparer.Default);
        readonly ConcurrentBag<Usage>                    _usages  = [];

        volatile bool _subscriptionsUseMaps;

        public void AddNamedType(ITypeSymbol type) => _named.TryAdd(type, true);

        public void AddRule(EventMapRule rule) {
            if (rule.HasName) AddNamedType(rule.StoredType);
            _stored.TryAdd(rule.StoredType, true);
            (rule.IsWritten ? _written : _read).TryAdd(rule.DomainType, true);
        }

        public void AddMapInSubscription() => _subscriptionsUseMaps = true;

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
                UsageKind.Write        => _written.ContainsKey(usage.Type) || _stored.ContainsKey(usage.Type),
                UsageKind.Replay       => _written.ContainsKey(usage.Type) || _stored.ContainsKey(usage.Type) || _read.ContainsKey(usage.Type),
                // Any map of the project counts, as it isn't checked which one the subscription uses
                UsageKind.Subscription => _subscriptionsUseMaps && (_written.ContainsKey(usage.Type) || _read.ContainsKey(usage.Type)),
                _                      => false,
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

        if (method.Name == "UseEventMap" && DerivesFrom(method.ContainingType, knownTypes.SubscriptionBuilder)) {
            events.AddMapInSubscription();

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
            if (op is IObjectCreationOperation create && IsEventCreation(create)) events.AddUsage(create.Type, UsageKind.Write, create.Syntax);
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

        var types   = method.TypeArguments;
        var hasName = method.Parameters.Any(x => x.Type.SpecialType == SpecialType.System_String);

        return (method.Name, types.Length) switch {
            ("Map", 1)  => new(types[0], types[0], isWritten: true, hasName),
            ("Map", 2)  => new(types[1], types[0], isWritten: true, hasName),
            ("Read", 2) => new(types[0], types[1], isWritten: false, hasName),
            _           => null
        };
    }

    static void AnalyzeObjectCreation(OperationAnalysisContext ctx, KnownTypeSymbols knownTypes, EventTypes events) {
        // Global safety net for method groups passed into Act where we couldn't traverse the body via the invocation site.
        // If the object creation is within a method that appears to be an Act handler (returns NewEvents/ IEnumerable<object>), warn.
        if (ctx.Operation is not IObjectCreationOperation create) return;

        // This runs for all the code in the project, so the cheap check goes first
        if (GetEnclosingMethod(create) is not { } method || !ReturnsNewEvents(method)) return;

        // Creations inside lambdas passed to Act/ActAsync are reported by the invocation traversal; skip them here
        if (!IsWithinFunctionalActInvocation(create, knownTypes) && IsEventCreation(create)) {
            events.AddUsage(create.Type, UsageKind.Write, create.Syntax);
        }
    }

    static bool IsEventCreation(IObjectCreationOperation create) => IsEvent(create) && !IsPartOfEvent(create);

    static bool IsEvent(IObjectCreationOperation create) => create.Type is { } type && IsConcreteEvent(type) && !IsBatch(create, type);

    // A collection supplies the events, unless it's an element of another one
    static bool IsBatch(IObjectCreationOperation create, ITypeSymbol type) => IsCollection(type) && !GetUses(create, NewLocalSet()).Any(IsElement);

    static bool IsElement(IOperation value)
        => value.Parent switch {
            // The compiler creates the collection for arguments of a params parameter, such as values to log
            IArrayInitializerOperation or ICollectionExpressionOperation                        => !value.Parent.IsImplicit,
            IReturnOperation { Kind: OperationKind.YieldReturn }                                => true,
            ISimpleAssignmentOperation assignment                                               => assignment.Value == value && GetCollectionOfSlot(assignment.Target) != null,
            IArgumentOperation { Parent: IInvocationOperation { TargetMethod: var method } }    => method.Name is "Add" or "Insert" && IsCollection(method.ContainingType),
            _                                                                                   => false,
        };

    // An object created in the arguments or the initializer of an event is its value, such as Money in new Deposited(new Money(5)).
    // The value can also be in a local variable or a collection first. If it's used anywhere else, it can be an event.
    static bool IsPartOfEvent(IOperation value) => IsPartOfEvent(value, NewLocalSet());

    static bool IsPartOfEvent(IOperation value, HashSet<ISymbol> visited) => GetUses(value, visited).All(x => IsInsideEvent(x, visited));

    static bool IsInsideEvent(IOperation value, HashSet<ISymbol> visited) {
        var child = value;

        for (var p = value.Parent; p is not (null or IAnonymousFunctionOperation or ILocalFunctionOperation); child = p, p = p.Parent) {
            if (GetChangedLocal(p, child) is { } collection) return IsLocalPartOfEvent(collection, visited);

            switch (p) {
                case IObjectCreationOperation create when IsEvent(create):
                    return true;
                case IObjectCreationOperation or IArrayCreationOperation or ICollectionExpressionOperation:
                    return IsPartOfEvent(p, visited);
            }
        }

        return false;
    }

    // Gets the local collection that the operation adds the value to, such as notes in notes.Add(value) or notes[0] = value
    static ILocalReferenceOperation? GetChangedLocal(IOperation operation, IOperation value)
        => operation switch {
            IArgumentOperation { Parent: IInvocationOperation { Instance: ILocalReferenceOperation local } call } when IsStatement(call) && IsCollection(local.Type)
                => local,
            ISimpleAssignmentOperation assignment when assignment.Value == value
                => GetCollectionOfSlot(assignment.Target) as ILocalReferenceOperation,
            _ => null,
        };

    static IOperation? GetCollectionOfSlot(IOperation target)
        => target switch {
            IArrayElementReferenceOperation element                                                             => element.ArrayReference,
            IPropertyReferenceOperation { Property.IsIndexer: true, Instance: { } x } when IsCollection(x.Type) => x,
            _                                                                                                   => null,
        };

    static bool IsLocalPartOfEvent(ILocalReferenceOperation collection, HashSet<ISymbol> visited) {
        if (!visited.Add(collection.Local)) return true;

        var isEvent = GetRoot(collection).Descendants()
            .OfType<IVariableDeclaratorOperation>()
            .Any(x => SymbolEqualityComparer.Default.Equals(x.Symbol, collection.Local) && GetCreation(x.Initializer?.Value) is { } create && IsEvent(create));

        if (isEvent) return true;

        var references = GetReferences(collection, collection.Local);

        return references.Length > 0 && references.Where(x => !IsOnlyRead(x)).SelectMany(x => GetUses(x, visited)).All(x => IsInsideEvent(x, visited));
    }

    static IObjectCreationOperation? GetCreation(IOperation? value)
        => value switch {
            IObjectCreationOperation create => create,
            IConversionOperation conversion => GetCreation(conversion.Operand),
            _                               => null,
        };

    // Finds where the local is used. Changing the collection doesn't count.
    static ILocalReferenceOperation[] GetReferences(IOperation operation, ILocalSymbol local)
        => [
            .. GetRoot(operation).Descendants()
                .OfType<ILocalReferenceOperation>()
                .Where(x => SymbolEqualityComparer.Default.Equals(x.Local, local) && !IsOnlyChanged(x)),
        ];

    static bool IsOnlyChanged(IOperation value)
        => value.Parent switch {
            IInvocationOperation call               => call.Instance == value && IsStatement(call),
            IPropertyReferenceOperation property    => property.Instance == value && property.Property.IsIndexer && IsAssigned(property),
            IArrayElementReferenceOperation element => element.ArrayReference == value && IsAssigned(element),
            _                                       => false,
        };

    // The code gets something from the value, like id.Value, notes.Count or notes.Any(), or compares it, but the value itself doesn't go anywhere.
    // A property of a collection can supply its elements, such as Values of a dictionary, unless it's only read too.
    static bool IsOnlyRead(IOperation value) {
        while (value.Parent is IConversionOperation) value = value.Parent;

        return value.Parent switch {
            IPropertyReferenceOperation property => property.Instance == value
             && !property.Property.IsIndexer
             && (!IsCollection(value.Type) || !IsCollection(property.Type) || IsOnlyRead(property)),
            IArgumentOperation { Parent: IInvocationOperation call } => call.TargetMethod.ContainingType is { Name: "Enumerable" } type
             && IsInSystemNamespace(type)
             && IsBooleanOrInteger(call.Type),
            // Such as notes?.Any() and notes?.Count
            IConditionalAccessOperation access => access.Operation == value && IsBooleanOrInteger(access.Type),
            IIsPatternOperation pattern        => !pattern.Pattern.DescendantsAndSelf().Any(HasVariable),
            IBinaryOperation                   => true,
            _                                  => false,
        };

        static bool HasVariable(IOperation pattern)
            => pattern is IDeclarationPatternOperation { DeclaredSymbol: not null } or IRecursivePatternOperation { DeclaredSymbol: not null };
    }

    static bool IsBooleanOrInteger(ITypeSymbol? type)
        => type is INamedTypeSymbol { OriginalDefinition.SpecialType: SpecialType.System_Nullable_T } nullable
            ? IsBooleanOrInteger(nullable.TypeArguments[0])
            : type?.SpecialType is SpecialType.System_Boolean or SpecialType.System_Int32;

    static bool IsAssigned(IOperation target) => target.Parent is ISimpleAssignmentOperation assignment && assignment.Target == target;

    static bool IsStatement(IInvocationOperation call) => call.Parent is IExpressionStatementOperation;

    static IOperation GetRoot(IOperation operation) {
        while (operation.Parent != null) operation = operation.Parent;

        return operation;
    }

    // Follows the value through conversions, branches and local variables to where it's used.
    // A local can be used in its own initializer, or reached in several ways, so each of them is only followed once.
    static IEnumerable<IOperation> GetUses(IOperation value, HashSet<ISymbol> visited) {
        while (IsSameValue(value, value.Parent)) value = value.Parent!;

        if (value.Parent is not IVariableInitializerOperation { Parent: IVariableDeclaratorOperation { Symbol: var local } }) return [value];
        if (!visited.Add(local)) return [];

        var references = GetReferences(value, local);

        return references.Length == 0 ? [value] : [.. references.Where(x => !IsOnlyRead(x)).SelectMany(x => GetUses(x, visited))];
    }

    static HashSet<ISymbol> NewLocalSet() => new(SymbolEqualityComparer.Default);

    static bool IsSameValue(IOperation value, IOperation? parent)
        => parent switch {
            IConversionOperation or IParenthesizedOperation or ICoalesceOperation => true,
            IConditionalOperation conditional                                     => conditional.Condition != value && conditional.Type != null,
            ISwitchExpressionArmOperation arm                                     => arm.Value == value,
            ISwitchExpressionOperation switchExpression                           => switchExpression.Value != value,
            _                                                                     => false,
        };

    static bool IsCollection(ITypeSymbol? type) => type != null && type.AllInterfaces.Any(x => x.SpecialType == SpecialType.System_Collections_IEnumerable);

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
