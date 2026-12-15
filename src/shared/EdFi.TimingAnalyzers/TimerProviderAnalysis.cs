// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace EdFi.TimingAnalyzers;

internal sealed class TimerProviderAnalysis(INamedTypeSymbol? timeProvider)
{
    private readonly IPropertySymbol? _system = timeProvider
        ?.GetMembers("System")
        .OfType<IPropertySymbol>()
        .FirstOrDefault();
    private readonly IMethodSymbol? _createTimer = timeProvider
        ?.GetMembers("CreateTimer")
        .OfType<IMethodSymbol>()
        .FirstOrDefault(m => m.IsVirtual && m.Parameters.Length == 4);

    public bool UsesSystemTimer(IOperation provider, CancellationToken cancellationToken)
    {
        var value = Resolve(provider, cancellationToken);
        if (IsSystem(value))
        {
            return true;
        }

        // Only a construction or a sealed type rules out a runtime subtype with its own timer.
        if (
            _createTimer is null
            || IsNullConstant(value)
            || (value is not IObjectCreationOperation && value.Type is not { IsSealed: true })
        )
        {
            return false;
        }

        // An override anywhere in the hierarchy can change how timers run. Hiding the method
        // or overriding timestamp reads leaves the framework's virtual timer in use.
        for (var type = value.Type; type is not null; type = type.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(type, timeProvider))
            {
                return true;
            }

            if (
                type.GetMembers(_createTimer.Name)
                    .OfType<IMethodSymbol>()
                    .Any(m => SymbolEqualityComparer.Default.Equals(m.OverriddenMethod, _createTimer))
            )
            {
                return false;
            }
        }

        return false;
    }

    private bool IsSystem(IOperation value) =>
        value is IPropertyReferenceOperation property
        && SymbolEqualityComparer.Default.Equals(property.Property, _system);

    private static bool IsNullConstant(IOperation value) =>
        value.ConstantValue is { HasValue: true, Value: null };

    private static IOperation UnwrapConversions(IOperation value)
    {
        while (
            value is IConversionOperation conversion
            && (
                conversion.Conversion.IsIdentity
                || conversion.Conversion is { IsReference: true, IsImplicit: true }
                // Roslyn wraps target-typed new() in a separate implicit conversion.
                || conversion is { IsImplicit: true, OperatorMethod: null, Operand: IObjectCreationOperation }
            )
        )
        {
            value = conversion.Operand;
        }
        return value;
    }

    private IOperation Resolve(IOperation value, CancellationToken cancellationToken)
    {
        while (true)
        {
            value = UnwrapConversions(value);
            switch (value)
            {
                case ILocalReferenceOperation local
                    when UnchangedValue(local, cancellationToken) is { } assigned:
                    // A later assignment must resolve directly so alias chains always lead backwards.
                    if (assigned.Syntax.Span.End > local.Syntax.SpanStart)
                    {
                        var direct = UnwrapConversions(assigned);
                        return
                            direct is IObjectCreationOperation || IsSystem(direct) || IsNullConstant(direct)
                            ? direct
                            : local;
                    }
                    value = assigned;
                    break;
                case ICoalesceOperation coalesce:
                    var left = Resolve(coalesce.Value, cancellationToken);
                    if (
                        IsNullConstant(left)
                        || (
                            coalesce.Value is IParameterReferenceOperation parameter
                            && coalesce.Parent is IArgumentOperation { Parent: { } call }
                            && ParameterNullGuard.ProvesNull(parameter.Parameter, call, cancellationToken)
                        )
                    )
                    {
                        value = coalesce.WhenNull;
                        break;
                    }
                    // Unless the left operand is definitely present, either clock could run.
                    return left is IObjectCreationOperation || IsSystem(left) ? left : coalesce;
                default:
                    return value;
            }
        }
    }

    internal static IOperation? UnchangedValue(
        ILocalReferenceOperation reference,
        CancellationToken cancellationToken
    )
    {
        var local = reference.Local;
        // Only follow an earlier declarator so aliases always lead backwards, even within a statement.
        if (
            local.RefKind != RefKind.None
            || reference.SemanticModel is not { } model
            || local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                is not VariableDeclaratorSyntax declaration
            || declaration.Parent is not VariableDeclarationSyntax variables
            || declaration.Span.End > reference.Syntax.SpanStart
        )
        {
            return null;
        }

        if (declaration.Initializer is null)
        {
            if (
                variables.Parent is not LocalDeclarationStatementSyntax statement
                || model.GetOperation(statement, cancellationToken)?.Parent is not IBlockOperation block
            )
            {
                return null;
            }

            // A local function can precede the sole assignment to a captured local.
            // C# requires assignment before the call.
            int searchEnd = reference.Syntax.SpanStart;
            if (
                reference.Syntax.FirstAncestorOrSelf<LocalFunctionStatementSyntax>() is { } function
                && block.Syntax.Span.Contains(function.Span)
            )
            {
                searchEnd = block.Syntax.Span.End;
            }

            var assignment = FindAssignment(block, local, searchEnd, cancellationToken);
            return
                assignment is not null
                && NoWritesOutside(assignment.Syntax)
                && NoWritesInside(assignment.Value.Syntax)
                ? assignment.Value
                : null;
        }

        // A for local is scoped to the loop. WrittenOutside on the whole statement would
        // miss every write that can change the value on this or a later iteration.
        if (variables.Parent is ForStatementSyntax loop)
        {
            if (
                (loop.Condition is not null && !NoWritesInside(loop.Condition))
                || !NoWritesInside(loop.Statement)
                || loop.Incrementors.Any(step => !NoWritesInside(step))
            )
            {
                return null;
            }
        }
        // A variable declared by a using statement is read-only throughout its body.
        else if (
            variables.Parent is not UsingStatementSyntax
            && (
                variables.Parent is not LocalDeclarationStatementSyntax definition
                || !NoWritesOutside(definition)
            )
        )
        {
            return null;
        }

        // Check callbacks in this local's own initializer and writes or ref escapes in later ones.
        foreach (var sibling in variables.Variables)
        {
            if (sibling.SpanStart < declaration.SpanStart || sibling.Initializer is null)
            {
                continue;
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (!NoWritesInside(sibling.Initializer.Value))
            {
                return null;
            }
        }

        return (model.GetOperation(declaration, cancellationToken) as IVariableDeclaratorOperation)
            ?.Initializer
            ?.Value;

        // Data flow includes writes in callbacks and through ref/out arguments.
        bool NoWritesOutside(SyntaxNode definition) =>
            model.AnalyzeDataFlow(definition) is { Succeeded: true } flow
            && !flow.WrittenOutside.Contains(local, SymbolEqualityComparer.Default);

        bool NoWritesInside(SyntaxNode region) =>
            model.AnalyzeDataFlow(region) is { Succeeded: true } flow
            && !flow.WrittenInside.Contains(local, SymbolEqualityComparer.Default);
    }

    private static ISimpleAssignmentOperation? FindAssignment(
        IBlockOperation block,
        ILocalSymbol local,
        int searchEnd,
        CancellationToken cancellationToken
    )
    {
        // Only follow standalone assignments in the declaring block.
        foreach (var candidate in block.Operations.OfType<IExpressionStatementOperation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (candidate.Syntax.Span.End > searchEnd)
            {
                break;
            }

            if (
                candidate.Operation is ISimpleAssignmentOperation { IsRef: false } assignment
                && assignment.Target is ILocalReferenceOperation target
                && SymbolEqualityComparer.Default.Equals(target.Local, local)
            )
            {
                return assignment;
            }
        }

        return null;
    }
}
