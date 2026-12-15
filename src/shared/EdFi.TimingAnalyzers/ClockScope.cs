// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace EdFi.TimingAnalyzers;

internal sealed class ClockScope(
    SemanticModel model,
    IOperation timerOperation,
    INamedTypeSymbol containingType,
    INamedTypeSymbol timeProvider,
    CancellationToken cancellationToken
)
{
    private readonly SyntaxNode _timer = timerOperation.Syntax;

    public static bool HasClock(OperationAnalysisContext context, INamedTypeSymbol? timeProvider)
    {
        var timer = context.Operation.Syntax;
        if (timeProvider is null || context.Operation.SemanticModel is not { } model)
        {
            return false;
        }

        var enclosing = model.GetEnclosingSymbol(timer.SpanStart, context.CancellationToken);
        if (enclosing?.ContainingType is not { } type)
        {
            return false;
        }

        var scope = new ClockScope(model, context.Operation, type, timeProvider, context.CancellationToken);
        return scope.HasClock(enclosing);
    }

    private bool HasClock(ISymbol enclosing)
    {
        // Lookup alone also returns parameters and members outside a static capture boundary.
        bool capturing = false;
        while (enclosing is IMethodSymbol method)
        {
            if (method.Parameters.Any(p => HasClockParameter(p, capturing)))
            {
                return true;
            }

            if (method.IsStatic)
            {
                return false;
            }

            if (method.MethodKind is not (MethodKind.LocalFunction or MethodKind.AnonymousFunction))
            {
                break;
            }

            if (HasCapturedLocal(method))
            {
                return true;
            }

            capturing = true;
            enclosing = method.ContainingSymbol;
        }

        bool instanceMethod = enclosing is IMethodSymbol;
        if (enclosing.IsStatic || (capturing && containingType.IsValueType && instanceMethod))
        {
            return false;
        }

        // A field initializer can read primary parameters directly, before 'this' is available.
        // In a method or callback the parameter must also be legal to capture.
        if (
            enclosing is not IMethodSymbol { MethodKind: MethodKind.Constructor }
            && containingType.InstanceConstructors.Any(ctor =>
                ctor.Parameters.Any(p => HasClockParameter(p, capturing || instanceMethod))
            )
        )
        {
            return true;
        }

        return instanceMethod
            && !_timer
                .Ancestors()
                .Any(n => n is ConstructorInitializerSyntax or PrimaryConstructorBaseTypeSyntax)
            && HasClockMember(containingType, includeFields: true);
    }

    private bool HasClockParameter(IParameterSymbol parameter, bool capturing)
    {
        if (
            parameter.IsDiscard
            || (capturing && (parameter.RefKind != RefKind.None || parameter.Type.IsRefLikeType))
        )
        {
            return false;
        }

        // Name lookup excludes shadowed parameters and parameters of unrelated constructors.
        if (!IsVisible(parameter))
        {
            return false;
        }

        bool available = IsClock(parameter.Type)
            ? !ParameterNullGuard.ProvesNull(parameter, timerOperation, cancellationToken)
            : HasClockMember(parameter.Type, includeFields: false);
        return available
            && (
                parameter.RefKind != RefKind.Out
                || model
                    .AnalyzeDataFlow(_timer)
                    ?.DefinitelyAssignedOnEntry.Contains(parameter, SymbolEqualityComparer.Default) == true
            );
    }

    private bool HasCapturedLocal(IMethodSymbol function)
    {
        var declaration = function.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
        if (declaration is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
        {
            return false;
        }

        // The callback can assign a captured local itself before reaching the timer.
        if (model.AnalyzeDataFlow(_timer)?.DefinitelyAssignedOnEntry.Any(IsClockLocal) == true)
        {
            return true;
        }

        if (
            declaration is LocalFunctionStatementSyntax
            && model.GetOperation(declaration, cancellationToken)?.Parent is { } scope
            && AssignedAtLocalFunctionUses(function, declaration, scope) is { } assigned
        )
        {
            return assigned.Any(IsClockLocal);
        }

        // For lambdas and unused local functions, keep the state at the declaration.
        return model.AnalyzeDataFlow(declaration)?.DefinitelyAssignedOnEntry.Any(IsClockLocal) == true;

        bool IsClockLocal(ISymbol symbol) =>
            symbol is ILocalSymbol { RefKind: RefKind.None } local
            && SymbolEqualityComparer.Default.Equals(local.ContainingSymbol, function.ContainingSymbol)
            && IsClock(local.Type)
            // Lookup also finds locals declared after the function body.
            && local.DeclaringSyntaxReferences.Any(r => r.Span.Start < _timer.SpanStart)
            && IsVisible(local);
    }

    private HashSet<ISymbol>? AssignedAtLocalFunctionUses(
        IMethodSymbol function,
        SyntaxNode declaration,
        IOperation scope
    )
    {
        if (scope is ISwitchCaseOperation { Parent: { } statement })
        {
            scope = statement;
        }

        // Calls and method group conversions can precede the declaration. The same clock
        // must be assigned at each use, including uses inside a sibling function.
        HashSet<ISymbol>? assigned = null;
        foreach (var operation in scope.Descendants())
        {
            cancellationToken.ThrowIfCancellationRequested();
            var target = operation switch
            {
                IInvocationOperation call => call.TargetMethod,
                IDelegateCreationOperation { Target: IMethodReferenceOperation reference } =>
                    reference.Method,
                _ => null,
            };
            if (
                target is null
                || !SymbolEqualityComparer.Default.Equals(target.OriginalDefinition, function)
                // Recursive uses already require an entry into this function.
                || declaration.Span.Contains(operation.Syntax.Span)
            )
            {
                continue;
            }

            // Arguments execute before the function, but its own writes happen after entry.
            var atUse = (
                operation.Syntax is InvocationExpressionSyntax invocation
                && invocation.ArgumentList.Arguments.LastOrDefault() is { } last
                    ? model.AnalyzeDataFlow(last.Expression)?.DefinitelyAssignedOnExit
                    : model.AnalyzeDataFlow(operation.Syntax)?.DefinitelyAssignedOnEntry
            ) ?? [];
            if (assigned is null)
            {
                assigned = new HashSet<ISymbol>(atUse, SymbolEqualityComparer.Default);
            }
            else
            {
                assigned.IntersectWith(atUse);
            }
            if (assigned.Count == 0)
            {
                break;
            }
        }
        return assigned;
    }

    private bool IsVisible(ISymbol symbol) =>
        model
            .LookupSymbols(_timer.SpanStart, name: symbol.Name)
            .Contains(symbol, SymbolEqualityComparer.Default);

    private bool HasClockMember(ITypeSymbol receiver, bool includeFields)
    {
        foreach (var member in model.LookupSymbols(_timer.SpanStart, receiver))
        {
            if (member.IsStatic || !member.CanBeReferencedByName)
            {
                continue;
            }

            if (includeFields && member is IFieldSymbol field && IsClock(field.Type))
            {
                return true;
            }

            if (
                member is IPropertySymbol { IsIndexer: false, GetMethod: { } getter } property
                && IsClock(property.Type)
                && model.Compilation.IsSymbolAccessibleWithin(getter, containingType, receiver)
            )
            {
                return true;
            }
        }
        return false;
    }

    private bool IsClock(ITypeSymbol type) =>
        model.Compilation.ClassifyCommonConversion(type, timeProvider)
            is { IsIdentity: true }
                or { IsReference: true, IsImplicit: true };
}
