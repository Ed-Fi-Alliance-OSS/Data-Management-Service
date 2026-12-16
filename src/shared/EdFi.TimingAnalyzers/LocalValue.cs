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

internal static class LocalValue
{
    public static IOperation? Unchanged(
        ILocalReferenceOperation reference,
        CancellationToken cancellationToken
    ) => Unchanged(reference.Local, reference, cancellationToken);

    public static IOperation? Unchanged(
        ILocalSymbol local,
        IOperation use,
        CancellationToken cancellationToken,
        bool allowNullAssignmentInCallback = false
    )
    {
        // Only follow an earlier declarator so aliases always lead backwards, even within a statement.
        if (
            local.RefKind != RefKind.None
            || use.SemanticModel is not { } model
            || local.DeclaringSyntaxReferences.FirstOrDefault()?.GetSyntax(cancellationToken)
                is not VariableDeclaratorSyntax declaration
            || declaration.Parent is not VariableDeclarationSyntax variables
            || declaration.Span.End > use.Syntax.SpanStart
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

            // A read of an uninitialized local requires definite assignment, even when
            // its only assignment appears after a local function that reads it.
            var assigned = SingleAssignment(block);
            if (assigned is not null || !allowNullAssignmentInCallback)
            {
                return assigned;
            }

            // For clock availability, also check earlier statements in the timer's own callback.
            var scope = use;
            while (scope is not IBlockOperation && scope.Parent is { } parent)
            {
                scope = parent;
            }
            if (
                scope is IBlockOperation callback
                && callback.Parent is IAnonymousFunctionOperation or ILocalFunctionOperation
            )
            {
                var earlier = SingleAssignment(callback, use.Syntax.SpanStart);
                return earlier?.ConstantValue is { HasValue: true, Value: null } ? earlier : null;
            }
            return null;
        }

        IOperation? SingleAssignment(IBlockOperation block, int before = int.MaxValue)
        {
            foreach (var candidate in block.Operations.OfType<IExpressionStatementOperation>())
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (candidate.Syntax.Span.End > before)
                {
                    break;
                }
                if (
                    candidate.Operation is ISimpleAssignmentOperation { IsRef: false } assignment
                    && assignment.Target is ILocalReferenceOperation target
                    && SymbolEqualityComparer.Default.Equals(target.Local, local)
                )
                {
                    return NoWritesOutside(assignment.Syntax) && NoWritesInside(assignment.Value.Syntax)
                        ? assignment.Value
                        : null;
                }
            }
            return null;
        }

        // A using variable is read-only. For a loop, WrittenOutside the entire
        // statement would miss writes in the body, condition and incrementors.
        bool unchanged = variables.Parent switch
        {
            LocalDeclarationStatementSyntax statement => NoWritesOutside(statement),
            UsingStatementSyntax => true,
            ForStatementSyntax loop => (loop.Condition is null || NoWritesInside(loop.Condition))
                && NoWritesInside(loop.Statement)
                && loop.Incrementors.All(NoWritesInside),
            _ => false,
        };
        if (!unchanged)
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
}
