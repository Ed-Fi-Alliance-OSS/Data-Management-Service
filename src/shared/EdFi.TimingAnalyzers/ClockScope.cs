// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace EdFi.TimingAnalyzers;

internal sealed class ClockScope(
    SemanticModel model,
    SyntaxNode timer,
    INamedTypeSymbol containingType,
    INamedTypeSymbol timeProvider,
    CancellationToken cancellationToken
)
{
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

        var scope = new ClockScope(model, timer, type, timeProvider, context.CancellationToken);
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
            && !timer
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
        if (
            !IsVisible(parameter)
            || (!IsClock(parameter.Type) && !HasClockMember(parameter.Type, includeFields: false))
        )
        {
            return false;
        }

        return parameter.RefKind != RefKind.Out
            || model
                .AnalyzeDataFlow(timer)
                ?.DefinitelyAssignedOnEntry.Contains(parameter, SymbolEqualityComparer.Default) == true;
    }

    private bool HasCapturedLocal(IMethodSymbol function)
    {
        var declaration = function.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken);
        if (declaration is not (AnonymousFunctionExpressionSyntax or LocalFunctionStatementSyntax))
        {
            return false;
        }

        // Local functions have their own definite assignment state. Check the enclosing scope
        // at declaration and the callback body for captures assigned before the timer.
        var owner = function.ContainingSymbol;
        return HasAssignedClock(declaration) || HasAssignedClock(timer);

        bool HasAssignedClock(SyntaxNode node) =>
            model
                .AnalyzeDataFlow(node)
                ?.DefinitelyAssignedOnEntry.OfType<ILocalSymbol>()
                .Any(local =>
                    local.RefKind == RefKind.None
                    && SymbolEqualityComparer.Default.Equals(local.ContainingSymbol, owner)
                    && IsClock(local.Type)
                    && IsVisible(local)
                ) == true;
    }

    private bool IsVisible(ISymbol symbol) =>
        model
            .LookupSymbols(timer.SpanStart, name: symbol.Name)
            .Contains(symbol, SymbolEqualityComparer.Default);

    private bool HasClockMember(ITypeSymbol receiver, bool includeFields)
    {
        foreach (var member in model.LookupSymbols(timer.SpanStart, receiver))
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
