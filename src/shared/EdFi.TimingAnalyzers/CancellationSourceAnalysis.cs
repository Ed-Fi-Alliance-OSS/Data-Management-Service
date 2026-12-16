// SPDX-License-Identifier: Apache-2.0
// Licensed to the Ed-Fi Alliance under one or more agreements.
// The Ed-Fi Alliance licenses this file to you under the Apache License, Version 2.0.
// See the LICENSE and NOTICES files in the project root for more information.

using System.Collections.Immutable;
using System.Linq;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;

namespace EdFi.TimingAnalyzers;

internal static class CancellationSourceAnalysis
{
    public static bool TryGetTimer(
        IInvocationOperation reset,
        CancellationToken cancellationToken,
        out ImmutableArray<IArgumentOperation> arguments,
        out SyntaxNode expression
    )
    {
        expression = reset.Syntax;
        var origin = reset.Instance;
        if (
            origin is IConditionalAccessInstanceOperation
            && reset.Parent is IConditionalAccessOperation access
        )
        {
            expression = access.Syntax;
            origin = access.Operation;
        }

        origin = TimingAnalyzer.UnwrapIdentityConversions(origin);
        origin = origin switch
        {
            ILocalReferenceOperation local => SingleDefinition(local.Local, origin, cancellationToken),
            IAssignmentOperation { Target: ILocalReferenceOperation target } => SingleDefinition(
                target.Local,
                origin,
                cancellationToken
            ),
            _ => origin,
        };

        origin = TimingAnalyzer.UnwrapIdentityConversions(origin);
        // Roslyn wraps a target-typed new in an implicit conversion.
        if (origin is IConversionOperation { IsImplicit: true, OperatorMethod: null } conversion)
        {
            origin = conversion.Operand;
        }

        var sourceType = reset.TargetMethod.ContainingType;
        arguments = origin switch
        {
            IObjectCreationOperation creation
                when SymbolEqualityComparer.Default.Equals(creation.Type, sourceType) => creation.Arguments,
            // A linked source schedules its resets independently of the input tokens.
            IInvocationOperation { TargetMethod.Name: "CreateLinkedTokenSource" } linked
                when SymbolEqualityComparer.Default.Equals(linked.TargetMethod.ContainingType, sourceType) =>
            [],
            _ => default,
        };
        return !arguments.IsDefault;
    }

    private static IOperation? SingleDefinition(
        ILocalSymbol local,
        IOperation receiver,
        CancellationToken cancellationToken
    )
    {
        if (
            local.RefKind != RefKind.None
            || local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                is not VariableDeclaratorSyntax syntax
            || receiver.SemanticModel?.GetOperation(syntax, cancellationToken)
                is not IVariableDeclaratorOperation declaration
        )
        {
            return null;
        }

        var initializer = declaration.Initializer?.Value;
        bool initializedToNull = initializer?.ConstantValue is { HasValue: true, Value: null };
        var value = initializedToNull ? null : initializer;

        // Inspect the declaring block, including writes in callbacks and after the capture.
        IOperation scope = declaration;
        while (scope is not IBlockOperation && scope.Parent is { } parent)
        {
            scope = parent;
        }
        foreach (var use in scope.Descendants().OfType<ILocalReferenceOperation>())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!SymbolEqualityComparer.Default.Equals(use.Local, local))
            {
                continue;
            }
            if (EscapesByReference(use))
            {
                return null;
            }

            // A local on the left of a deconstruction is nested inside one or more tuples.
            IOperation target = use;
            while (target.Parent is ITupleOperation tuple)
            {
                target = tuple;
            }
            if (target.Parent is not IAssignmentOperation assignment || assignment.Target != target)
            {
                continue;
            }

            bool assignsSource =
                assignment is ISimpleAssignmentOperation { IsRef: false }
                || (initializedToNull && assignment is ICoalesceAssignmentOperation);
            if (value is not null || !assignsSource)
            {
                return null;
            }
            // C# enforces definite assignment for an uninitialized local, even when captured.
            // A null initializer instead requires an explicit assignment before the reset.
            if (initializedToNull && !AssignedBeforeReset(assignment, receiver))
            {
                return null;
            }
            value = assignment.Value;
        }

        return value;
    }

    private static bool AssignedBeforeReset(IAssignmentOperation assignment, IOperation receiver)
    {
        if (assignment.Syntax == receiver.Syntax)
        {
            return true;
        }

        // Accept a standalone assignment, including one used as the receiver of an earlier call.
        var statement =
            assignment.Parent is IInvocationOperation call && call.Instance == assignment
                ? call.Parent
                : assignment.Parent;
        if (
            statement is not IExpressionStatementOperation { Parent: IBlockOperation block }
            || statement.Syntax.Span.End > receiver.Syntax.SpanStart
        )
        {
            return false;
        }

        // A local function can run before its declaration. A lambda can only run after creation.
        return receiver
            .Syntax.Ancestors()
            .TakeWhile(node => node is not LocalFunctionStatementSyntax)
            .Contains(block.Syntax);
    }

    private static bool EscapesByReference(ILocalReferenceOperation use)
    {
        // Parentheses and a null-forgiving operator can separate the name from ref or out.
        var syntax = use.Syntax;
        while (syntax.Parent is ParenthesizedExpressionSyntax or PostfixUnaryExpressionSyntax)
        {
            syntax = syntax.Parent;
        }
        return syntax.Parent is RefExpressionSyntax
            || (syntax.Parent is ArgumentSyntax argument && argument.RefKindKeyword != default);
    }
}
